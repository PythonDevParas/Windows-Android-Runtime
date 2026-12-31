using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace WAR.Tests.Runtime;

/// <summary>
/// Test-only loopback ADB wire protocol server implementing Tinydroid's exact
/// framing and abb_exec contract (verified against zhinea/tinydroid core/src/adb/).
/// Used strictly by automated tests — never shipped in production code.
/// </summary>
internal sealed class AdbProtocolTestServer : IAsyncDisposable
{
    private const uint CmdCnxn = 0x4e584e43u;
    private const uint CmdOpen = 0x4e45504fu;
    private const uint CmdOkay = 0x59414b4fu;
    private const uint CmdWrte = 0x45545257u;
    private const uint CmdClse = 0x45534c43u;
    private const uint Version = 0x01000001u;

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, string> _packages = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, List<int>> _sessions = new();
    private readonly Task _acceptTask;
    private uint _nextRemoteId = 100;
    private uint _nextSessionId = 7001;

    public int Port { get; }
    public string NextInstallResult { get; set; } = "Success\n";
    public int UploadChunkDelayMs { get; set; } = 0;
    public int LastReceivedBytes { get; private set; }
    public string? LastLaunchedComponent { get; private set; }
    public string? FailComponent { get; set; }
    public bool FailLaunch { get; set; }
    public List<string> SeenServices { get; } = [];
    public bool SimulateDropMidUpload { get; set; }

    public AdbProtocolTestServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    public void SeedPackage(string pkg, string apkPath) => _packages[pkg] = apkPath;

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch
            {
                break;
            }
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using var c = client;
        await using var stream = c.GetStream();
        try
        {
            var streams = new Dictionary<uint, StreamState>();
            while (!_cts.IsCancellationRequested)
            {
                var pkt = await ReadPacketAsync(stream, _cts.Token);
                if (pkt is null) break;

                if (pkt.Cmd == CmdCnxn)
                {
                    var banner = Encoding.UTF8.GetBytes(
                        "device::ro.product.name=tinydroid;ro.product.model=Tinydroid;features=shell_v2,cmd,stat_v2,ls_v2,abb_exec");
                    await WritePacketAsync(stream, CmdCnxn, Version, 65536, banner);
                }
                else if (pkt.Cmd == CmdOpen)
                {
                    var service = Encoding.UTF8.GetString(pkt.Data).TrimEnd('\0');
                    lock (SeenServices) SeenServices.Add(service);
                    var localId = pkt.Arg0;
                    var remoteId = _nextRemoteId++;

                    var st = new StreamState(localId, remoteId, service);
                    streams[remoteId] = st;
                    await WritePacketAsync(stream, CmdOkay, remoteId, localId, []);

                    if (st.ExpectedBytes == 0)
                    {
                        var reply = ExecuteService(st, 0);
                        if (reply.Length > 0)
                        {
                            await WritePacketAsync(stream, CmdWrte, remoteId, localId, Encoding.UTF8.GetBytes(reply));
                            _ = await ReadPacketAsync(stream, _cts.Token); // OKAY
                        }
                        await WritePacketAsync(stream, CmdClse, remoteId, localId, []);
                        streams.Remove(remoteId);
                    }
                }
                else if (pkt.Cmd == CmdWrte && streams.TryGetValue(pkt.Arg1, out var st))
                {
                    st.ReceivedBytes += pkt.Data.Length;
                    LastReceivedBytes = st.ReceivedBytes;

                    if (SimulateDropMidUpload && st.ReceivedBytes >= 32768)
                    {
                        c.Close();
                        break;
                    }

                    if (UploadChunkDelayMs > 0)
                        await Task.Delay(UploadChunkDelayMs, _cts.Token);

                    await WritePacketAsync(stream, CmdOkay, st.RemoteId, st.LocalId, []);

                    if (st.ExpectedBytes > 0 && st.ReceivedBytes >= st.ExpectedBytes)
                    {
                        var reply = ExecuteService(st, st.ReceivedBytes);
                        if (reply.Length > 0)
                        {
                            await WritePacketAsync(stream, CmdWrte, st.RemoteId, st.LocalId, Encoding.UTF8.GetBytes(reply));
                        }
                        await WritePacketAsync(stream, CmdClse, st.RemoteId, st.LocalId, []);
                        streams.Remove(pkt.Arg1);
                    }
                }
                else if (pkt.Cmd == CmdClse)
                {
                    streams.Remove(pkt.Arg1);
                    await WritePacketAsync(stream, CmdClse, pkt.Arg1, pkt.Arg0, []);
                }
            }
        }
        catch
        {
            // Client disconnect / cancellation ends handler cleanly.
        }
    }

    private string ExecuteService(StreamState st, int uploadedBytes)
    {
        var args = ParseServiceArgs(st.Service);
        if (args.Length >= 2 && args[0] == "package")
        {
            switch (args[1])
            {
                case "install":
                    if (NextInstallResult.Contains("Success", StringComparison.Ordinal))
                        _packages["org.war.test"] = "/data/app/org.war.test.apk";
                    return NextInstallResult;
                case "install-create":
                {
                    var id = _nextSessionId++;
                    _sessions[id] = [];
                    return $"Success: created install session [{id}]\n";
                }
                case "install-write":
                {
                    var sIdx = Array.IndexOf(args, "-S");
                    var sid = sIdx >= 0 && sIdx + 2 < args.Length && uint.TryParse(args[sIdx + 2], out var parsed) ? parsed : 0;
                    if (_sessions.TryGetValue(sid, out var list)) list.Add(uploadedBytes);
                    return $"Success: streamed {uploadedBytes} bytes\n";
                }
                case "install-commit":
                {
                    var sid = args.Length >= 3 && uint.TryParse(args[2], out var p) ? p : 0;
                    return _sessions.Remove(sid) ? NextInstallResult : "Failure [INSTALL_FAILED_INTERNAL_ERROR: no such session]\n";
                }
                case "install-abandon":
                {
                    var sid = args.Length >= 3 && uint.TryParse(args[2], out var p) ? p : 0;
                    _sessions.Remove(sid);
                    return "Success\n";
                }
                case "uninstall":
                    return args.Length >= 3 && _packages.Remove(args[2]) ? "Success\n" : "Failure [DELETE_FAILED_INTERNAL_ERROR]\n";
                case "list":
                    return string.Join("", _packages.Select(kv => $"package:{kv.Value}={kv.Key}\n"));
                case "path":
                    return args.Length >= 3 && _packages.TryGetValue(args[2], out var pth) ? $"package:{pth}\n" : "";
                case "resolve-activity":
                    return args.Length >= 4 && _packages.ContainsKey(args[3])
                        ? $"priority=0 preferredOrder=0\n{args[3]}/{args[3]}.MainActivity\n"
                        : "";
            }
        }
        if (args.Length >= 4 && args[0] == "activity" && args[1] == "start" && args[2] == "-n")
        {
            LastLaunchedComponent = args[3];
            var shouldFail = FailLaunch || string.Equals(FailComponent, args[3], StringComparison.Ordinal);
            return shouldFail ? "Error: Activity class does not exist.\n" : $"Starting: Intent {{ cmp={args[3]} }}\n";
        }
        return "OK\n";
    }

    private static string[] ParseServiceArgs(string service)
    {
        if (service.StartsWith("abb_exec:", StringComparison.Ordinal))
            return service["abb_exec:".Length..].Split('\0');
        if (service.StartsWith("exec:", StringComparison.Ordinal))
            return service["exec:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return [service];
    }

    private sealed class StreamState
    {
        public uint LocalId { get; }
        public uint RemoteId { get; }
        public string Service { get; }
        public int ExpectedBytes { get; }
        public int ReceivedBytes { get; set; }

        public StreamState(uint localId, uint remoteId, string service)
        {
            LocalId = localId;
            RemoteId = remoteId;
            Service = service;

            var args = ParseServiceArgs(service);
            if (args.Length >= 2 && args[0] == "package" &&
                (args[1] == "install" || args[1] == "install-write"))
            {
                var idx = Array.IndexOf(args, "-S");
                if (idx >= 0 && idx + 1 < args.Length && int.TryParse(args[idx + 1], out var n))
                    ExpectedBytes = n;
            }
        }
    }

    private sealed record Packet(uint Cmd, uint Arg0, uint Arg1, byte[] Data);

    private static async Task<Packet?> ReadPacketAsync(NetworkStream s, CancellationToken ct)
    {
        var hdr = await ReadExactAsync(s, 24, ct);
        if (hdr is null) return null;
        var cmd = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0));
        var a0 = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4));
        var a1 = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(8));
        var len = (int)BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(12));
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(20));
        if (magic != ~cmd) throw new InvalidDataException("Bad ADB magic.");
        var data = len > 0 ? await ReadExactAsync(s, len, ct) ?? throw new EndOfStreamException() : [];
        return new Packet(cmd, a0, a1, data);
    }

    private static async Task<byte[]?> ReadExactAsync(NetworkStream s, int count, CancellationToken ct)
    {
        var buf = new byte[count];
        int got = 0;
        while (got < count)
        {
            var n = await s.ReadAsync(buf.AsMemory(got, count - got), ct);
            if (n <= 0) return null;
            got += n;
        }
        return buf;
    }

    private static async Task WritePacketAsync(NetworkStream s, uint cmd, uint a0, uint a1, byte[] data)
    {
        var hdr = new byte[24];
        uint sum = 0;
        if (cmd == CmdCnxn) foreach (var b in data) sum += b;
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0), cmd);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4), a0);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(8), a1);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(12), (uint)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(16), sum);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(20), ~cmd);
        await s.WriteAsync(hdr);
        if (data.Length > 0) await s.WriteAsync(data);
        await s.FlushAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
    }
}
