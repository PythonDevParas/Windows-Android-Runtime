using System.Text;

namespace WAR.Core;

public sealed class Logger : IDisposable
{
    private const long MaxLogBytes = 2 * 1024 * 1024;
    private readonly object _lock = new();
    private readonly string _logPath;
    private StreamWriter? _writer;
    private bool _disposed;

    public string LogPath => _logPath;

    public Logger(string? customLogDirectory = null)
    {
        var dir = string.IsNullOrWhiteSpace(customLogDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WAR",
                "logs")
            : customLogDirectory;

        try
        {
            Directory.CreateDirectory(dir);
        }
        catch
        {
            dir = Path.Combine(Path.GetTempPath(), "WAR", "logs");
            Directory.CreateDirectory(dir);
        }

        _logPath = Path.Combine(dir, "war.log");
        RotateIfNeeded();
    }

    public void Info(string component, string message) => Write("INFO", component, message);
    public void Warn(string component, string message) => Write("WARN", component, message);
    public void Error(string component, string message, Exception? ex = null)
    {
        var text = ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        Write("ERROR", component, text);
    }

    private void Write(string level, string component, string message)
    {
        lock (_lock)
        {
            if (_disposed) return;
            try
            {
                EnsureWriter();
                var sanitized = message.Replace('\r', ' ').Replace('\n', ' ');
                var line = $"{DateTime.UtcNow:O} [{level}] [{component}] {sanitized}";
                _writer?.WriteLine(line);
                _writer?.Flush();
            }
            catch
            {
                // Logging must never crash installation or app launching.
            }
        }
    }

    private void EnsureWriter()
    {
        if (_writer is not null) return;
        var fs = new FileStream(_logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _writer = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = false };
    }

    private void RotateIfNeeded()
    {
        try
        {
            if (!File.Exists(_logPath)) return;
            var fi = new FileInfo(_logPath);
            if (fi.Length < MaxLogBytes) return;
            var backup = _logPath + ".1";
            if (File.Exists(backup)) File.Delete(backup);
            File.Move(_logPath, backup);
        }
        catch
        {
            // Ignore rotation errors if another WAR instance holds the file.
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                _writer?.Dispose();
            }
            catch
            {
            }
            _writer = null;
        }
    }
}
