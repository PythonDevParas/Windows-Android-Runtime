using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using WAR.Core.Models;

namespace WAR.Core;

/// <summary>
/// Local-only Windows Named Pipe IPC server secured to the current user SID.
/// Sends newline-delimited structured JSON status updates to WAR Installer and
/// receives validated cancellation / queue commands.
/// </summary>
public sealed class IPCServer : IAsyncDisposable
{
    private const int MaxIncomingMessageBytes = 64 * 1024;

    private readonly string _pipeName;
    private readonly Logger _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private NamedPipeServerStream? _pipe;
    private StreamWriter? _writer;
    private Task? _acceptTask;
    private Task? _readTask;
    private volatile bool _clientConnected;

    public string PipeName => _pipeName;
    public bool IsClientConnected => _clientConnected;

    public event Action? CancelRequested;
    public event Action<string>? EnqueueApkRequested;

    public IPCServer(string pipeName, Logger logger)
    {
        if (string.IsNullOrWhiteSpace(pipeName) || !pipeName.StartsWith("WAR.", StringComparison.Ordinal))
            throw new ArgumentException("Pipe name must begin with 'WAR.'", nameof(pipeName));
        if (pipeName.Contains('\\') || pipeName.Contains('/'))
            throw new ArgumentException("Pipe name must not contain path separators.", nameof(pipeName));

        _pipeName = pipeName;
        _logger = logger;
    }

    public static PipeSecurity CreateCurrentUserPipeSecurity()
    {
        var security = new PipeSecurity();
        var currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser is not null)
        {
            security.AddAccessRule(new PipeAccessRule(currentUser, PipeAccessRights.FullControl, AccessControlType.Allow));
        }
        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        security.AddAccessRule(new PipeAccessRule(systemSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    public void Start()
    {
        var security = CreateCurrentUserPipeSecurity();
        _pipe = NamedPipeServerStreamAcl.Create(
            _pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 16 * 1024,
            outBufferSize: 16 * 1024,
            security);

        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    public async Task<bool> WaitForClientAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!_clientConnected && DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(30, cancellationToken);
        }
        return _clientConnected;
    }

    public async Task SendStatusAsync(IpcStatusMessage message, CancellationToken cancellationToken = default)
    {
        if (!_clientConnected || _writer is null) return;
        var json = JsonSerializer.Serialize(message);
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (_writer is not null && _pipe is { IsConnected: true })
            {
                await _writer.WriteLineAsync(json);
                await _writer.FlushAsync(cancellationToken);
            }
        }
        catch (IOException)
        {
            _clientConnected = false;
        }
        catch (ObjectDisposedException)
        {
            _clientConnected = false;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task AcceptLoopAsync()
    {
        if (_pipe is null) return;
        try
        {
            await _pipe.WaitForConnectionAsync(_cts.Token);
            _writer = new StreamWriter(_pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = false };
            _clientConnected = true;
            _logger.Info("IPCServer", $"Client connected on pipe '{_pipeName}'.");
            _readTask = Task.Run(ReadLoopAsync);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.Warn("IPCServer", $"Pipe accept ended: {ex.Message}");
        }
    }

    private async Task ReadLoopAsync()
    {
        if (_pipe is null) return;
        try
        {
            using var reader = new StreamReader(_pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            while (!_cts.IsCancellationRequested && _pipe.IsConnected)
            {
                var line = await reader.ReadLineAsync(_cts.Token);
                if (line is null) break;
                if (line.Length == 0 || line.Length > MaxIncomingMessageBytes) continue;

                IpcClientCommand? cmd;
                try
                {
                    cmd = JsonSerializer.Deserialize<IpcClientCommand>(line);
                }
                catch (JsonException)
                {
                    _logger.Warn("IPCServer", "Rejected malformed JSON IPC command.");
                    continue;
                }

                if (cmd is null || string.IsNullOrWhiteSpace(cmd.Action)) continue;

                if (cmd.Action.Equals("cancel", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.Info("IPCServer", "Received cancel command from WAR Installer.");
                    CancelRequested?.Invoke();
                }
                else if (cmd.Action.Equals("enqueue", StringComparison.OrdinalIgnoreCase) &&
                         !string.IsNullOrWhiteSpace(cmd.ApkPath))
                {
                    EnqueueApkRequested?.Invoke(cmd.ApkPath);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            _clientConnected = false;
        }
    }

    public static async Task<bool> TrySendCommandToExistingPipeAsync(string pipeName, IpcClientCommand cmd, int timeoutMs = 1500)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeoutMs);
            var json = JsonSerializer.Serialize(cmd) + "\n";
            var bytes = Encoding.UTF8.GetBytes(json);
            await client.WriteAsync(bytes);
            await client.FlushAsync();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _clientConnected = false;
        try { _writer?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }

        if (_acceptTask is not null)
        {
            try { await _acceptTask.WaitAsync(TimeSpan.FromMilliseconds(500)); } catch { }
        }
        if (_readTask is not null)
        {
            try { await _readTask.WaitAsync(TimeSpan.FromMilliseconds(500)); } catch { }
        }
        _writeLock.Dispose();
        _cts.Dispose();
    }
}
