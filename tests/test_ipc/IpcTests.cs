using System.Diagnostics;
using WAR.Core;
using WAR.Core.Models;

namespace WAR.Tests.Ipc;

internal static class IpcTests
{
    public static async Task RunAllAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "war-ipc-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        using var logger = new Logger(Path.Combine(tempDir, "logs"));

        try
        {
            var pipeName = $"WAR.Test.{Guid.NewGuid():N}"[..24];
            await using var server = new IPCServer(pipeName, logger);
            var cancelTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.CancelRequested += () => cancelTcs.TrySetResult();
            server.Start();

            // Exercise the REAL Python ipc_client.py against the REAL C# Named Pipe server.
            var python = ProcessManager.FindPythonExecutable(preferWindowless: false);
            TestRunner.AssertTrue(python is not null, "Python executable required for IPC cross-process test.");

            var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            var installerDir = Path.Combine(repoRoot, "src", "WAR.Installer");
            var pyScript = $$"""
                import sys, time
                sys.path.insert(0, r'{{installerDir}}')
                from ipc_client import NamedPipeClient
                received = []
                done = []
                c = NamedPipeClient('{{pipeName}}', lambda m: received.append(m), lambda r: done.append(r))
                c.connect_and_start()
                deadline = time.time() + 5
                while len(received) < 2 and time.time() < deadline:
                    time.sleep(0.05)
                assert len(received) == 2, f'Expected 2 messages, got {received}'
                assert received[0]['progress'] is None
                assert received[0]['compat_status'] == 'Compatible'
                assert received[1]['progress'] == 45
                assert received[1]['app_name'] == 'Sample Game'
                assert received[1]['icon_path'] == r'C:\temp\preview.png'
                assert c.send_cancel('install')
                time.sleep(0.2)
                c.close()
                """;

            var psi = new ProcessStartInfo
            {
                FileName = python!,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(pyScript);
            using var proc = Process.Start(psi)!;

            var connected = await server.WaitForClientAsync(TimeSpan.FromSeconds(5));
            TestRunner.AssertTrue(connected, "Python ipc_client.py connected to C# IPCServer");

            await server.SendStatusAsync(new IpcStatusMessage
            {
                Operation = "install",
                File = "sample.apk",
                Status = "checking",
                Progress = null,
                CompatStatus = "Compatible",
                Message = "Checking APK..."
            });
            await server.SendStatusAsync(new IpcStatusMessage
            {
                Operation = "install",
                File = "sample.apk",
                AppName = "Sample Game",
                IconPath = @"C:\temp\preview.png",
                Status = "installing",
                Progress = 45,
                Message = "Installing package..."
            });

            var gotCancel = await Task.WhenAny(cancelTcs.Task, Task.Delay(5000)) == cancelTcs.Task;
            TestRunner.AssertTrue(gotCancel, "Cancel command received from Python NamedPipeClient");

            await proc.WaitForExitAsync();
            var stderr = await proc.StandardError.ReadToEndAsync();
            TestRunner.AssertEqual(0, proc.ExitCode, $"Python IPC client exit code (stderr: {stderr})");
            Console.WriteLine("  OK: C# IPCServer <-> Python ipc_client.py round-trip (null progress, 45%, cancel)");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
