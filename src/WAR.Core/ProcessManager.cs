using System.Diagnostics;

namespace WAR.Core;

/// <summary>
/// Manages safe, shell-free launching and teardown of the lightweight Python
/// WAR Installer progress window and single-instance WAR Core coordination.
/// </summary>
public sealed class ProcessManager
{
    private readonly Logger _logger;

    public ProcessManager(Logger logger)
    {
        _logger = logger;
    }

    public Process? LaunchInstallerWindow(string pipeName, string apkFileName, int autoCloseMs = 1200)
    {
        var installerScript = FindInstallerScript();
        if (installerScript is null)
        {
            _logger.Warn("ProcessManager", "WAR.Installer/main.py not found; continuing without Python progress window.");
            return null;
        }

        // Prefer bundled compiled WARInstaller.exe if present in the distribution folder.
        var bundledExe = Path.Combine(AppContext.BaseDirectory, "installer", "WARInstaller.exe");
        if (File.Exists(bundledExe))
        {
            return StartSafe(bundledExe, ["--pipe", pipeName, "--file", apkFileName, "--auto-close-ms", autoCloseMs.ToString()], Path.GetDirectoryName(bundledExe));
        }

        var pythonExe = FindPythonExecutable(preferWindowless: true);
        if (pythonExe is null)
        {
            _logger.Warn("ProcessManager", "Python (pythonw.exe / python.exe) not found; continuing without PySide6 window.");
            return null;
        }

        return StartSafe(
            pythonExe,
            [installerScript, "--pipe", pipeName, "--file", apkFileName, "--auto-close-ms", autoCloseMs.ToString()],
            Path.GetDirectoryName(installerScript));
    }

    public static void TryCloseProcessGracefully(Process? proc, int timeoutMs = 2500)
    {
        if (proc is null) return;
        try
        {
            if (proc.HasExited) return;
            if (!proc.WaitForExit(timeoutMs))
            {
                proc.Kill(entireProcessTree: false);
                proc.WaitForExit(1500);
            }
        }
        catch
        {
            // Ignore teardown race conditions.
        }
        finally
        {
            proc.Dispose();
        }
    }

    private Process? StartSafe(string exePath, IEnumerable<string> args, string? workDir)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = workDir ?? AppContext.BaseDirectory
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }
            var p = Process.Start(psi);
            _logger.Info("ProcessManager", $"Started helper process PID={p?.Id} ({Path.GetFileName(exePath)}).");
            return p;
        }
        catch (Exception ex)
        {
            _logger.Error("ProcessManager", $"Failed to start '{exePath}'", ex);
            return null;
        }
    }

    private static string? FindInstallerScript()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "installer", "main.py"),
            Path.Combine(baseDir, "WAR.Installer", "main.py"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "WAR.Installer", "main.py")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "src", "WAR.Installer", "main.py")),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public static string? FindPythonExecutable(bool preferWindowless)
    {
        var names = preferWindowless
            ? new[] { "pythonw.exe", "python.exe" }
            : new[] { "python.exe", "pythonw.exe" };

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                var full = Path.Combine(dir, name);
                if (File.Exists(full)) return full;
            }
        }

        // Check standard per-user Python 3.x locations.
        var localPrograms = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "Python");
        if (Directory.Exists(localPrograms))
        {
            foreach (var sub in Directory.GetDirectories(localPrograms, "Python3*").OrderByDescending(x => x))
            {
                foreach (var name in names)
                {
                    var full = Path.Combine(sub, name);
                    if (File.Exists(full)) return full;
                }
            }
        }

        return null;
    }
}
