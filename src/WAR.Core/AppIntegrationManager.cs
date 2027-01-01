using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using WAR.Core.Models;

namespace WAR.Core;

public sealed record SavedAppRecord(
    string PackageName,
    string ApplicationName,
    string? LaunchActivity,
    string? IconPath,
    string? ShortcutPath,
    string? StartMenuShortcutPath = null);

public sealed class AppIntegrationManager
{
    public const string StartMenuFolderName = "WAR Apps";
    private const uint ShcneUpdateDir = 0x00001000;
    private const uint ShcnfPathW = 0x0005;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, string dwItem1, IntPtr dwItem2);

    private readonly Logger _logger;

    public AppIntegrationManager(Logger logger)
    {
        _logger = logger;
    }

    public static string GetAppsRootDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WAR", "apps");

    public static string GetStartMenuAppsDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), StartMenuFolderName);

    public static string GetAppDirectory(string packageName) =>
        Path.Combine(GetAppsRootDirectory(), SanitizeName(packageName));

    public SavedAppRecord SaveAppAndCreateShortcut(ApkMetadata apk, string warExePath, string? launchArgsOverride = null)
    {
        // Keep hidden background compatibility packages (FakeStore / microG / GMS) free of launcher icons and shortcuts.
        if (AppRegistry.IsHiddenBackgroundPackage(apk.PackageName))
        {
            _logger.Info("AppIntegration", $"Skipping shortcuts for hidden background package '{apk.PackageName}'.");
            return new SavedAppRecord(apk.PackageName, apk.ApplicationName, apk.LaunchActivity, null, null, null);
        }

        var appDir = GetAppDirectory(apk.PackageName);
        Directory.CreateDirectory(appDir);

        string? icoPath = null;
        if (!string.IsNullOrWhiteSpace(apk.IconEntryPath) && File.Exists(apk.FilePath))
        {
            icoPath = ExtractIconAsIco(apk.FilePath, apk.IconEntryPath, Path.Combine(appDir, "icon.ico"));
        }

        string? desktopShortcutPath = CreateDesktopShortcut(
            appName: apk.ApplicationName,
            packageName: apk.PackageName,
            warExePath: warExePath,
            iconPath: icoPath,
            launchArgsOverride: launchArgsOverride);

        string? startMenuShortcutPath = CreateStartMenuShortcut(
            appName: apk.ApplicationName,
            packageName: apk.PackageName,
            warExePath: warExePath,
            iconPath: icoPath,
            launchArgsOverride: launchArgsOverride);

        var record = new SavedAppRecord(
            apk.PackageName,
            apk.ApplicationName,
            apk.LaunchActivity,
            icoPath,
            desktopShortcutPath,
            startMenuShortcutPath);

        SaveAppRecord(appDir, apk.PackageName, record);
        return record;
    }

    public SavedAppRecord EnsureStartMenuShortcut(SavedAppRecord record, string warExePath) =>
        EnsureAppShortcuts(record, warExePath, createDesktopShortcut: false);

    public SavedAppRecord EnsureAppShortcuts(
        SavedAppRecord record,
        string warExePath,
        bool createDesktopShortcut = true,
        string? launchArgsOverride = null)
    {
        if (AppRegistry.IsHiddenBackgroundPackage(record.PackageName))
            return record;

        var desktopPath = record.ShortcutPath;
        var startMenuPath = record.StartMenuShortcutPath;
        bool changed = false;

        if (createDesktopShortcut &&
            (string.IsNullOrWhiteSpace(desktopPath) || !File.Exists(desktopPath)))
        {
            var createdDesktop = CreateDesktopShortcut(
                appName: record.ApplicationName,
                packageName: record.PackageName,
                warExePath: warExePath,
                iconPath: record.IconPath,
                launchArgsOverride: launchArgsOverride);
            if (!string.IsNullOrWhiteSpace(createdDesktop))
            {
                desktopPath = createdDesktop;
                changed = true;
            }
        }

        if (string.IsNullOrWhiteSpace(startMenuPath) || !File.Exists(startMenuPath))
        {
            var createdStartMenu = CreateStartMenuShortcut(
                appName: record.ApplicationName,
                packageName: record.PackageName,
                warExePath: warExePath,
                iconPath: record.IconPath,
                launchArgsOverride: launchArgsOverride);
            if (!string.IsNullOrWhiteSpace(createdStartMenu))
            {
                startMenuPath = createdStartMenu;
                changed = true;
            }
        }

        if (!changed)
        {
            return record;
        }

        var updated = record with
        {
            ShortcutPath = desktopPath,
            StartMenuShortcutPath = startMenuPath
        };
        var appDir = GetAppDirectory(record.PackageName);
        Directory.CreateDirectory(appDir);
        SaveAppRecord(appDir, record.PackageName, updated);
        return updated;
    }

    public static string? ConvertPngToIcoFile(string pngPath, string outputIcoPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(pngPath) || !File.Exists(pngPath))
                return null;

            var fi = new FileInfo(pngPath);
            if (fi.Length <= 0 || fi.Length > 4 * 1024 * 1024)
                return null;

            var png = File.ReadAllBytes(pngPath);
            var outDir = Path.GetDirectoryName(outputIcoPath);
            if (!string.IsNullOrWhiteSpace(outDir))
                Directory.CreateDirectory(outDir);
            return WritePngAsIco(png, outputIcoPath);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Extracts an APK's raster launcher icon (PNG/JPEG/WebP/ICO) into outputDir for
    /// immediate preview inside the WAR installer window. Returns null for XML-only
    /// or invalid entries so the installer falls back cleanly to a neutral monogram.
    /// </summary>
    public static string? ExtractPreviewIcon(string apkPath, string? entryPath, string outputDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath) ||
                string.IsNullOrWhiteSpace(entryPath) || string.IsNullOrWhiteSpace(outputDir))
                return null;

            using var fs = new FileStream(apkPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
            var entry = archive.GetEntry(entryPath);
            if (entry is null || entry.Length <= 0 || entry.Length > 4 * 1024 * 1024)
                return null;

            using var ms = new MemoryStream();
            using (var es = entry.Open()) es.CopyTo(ms);
            var bytes = ms.ToArray();

            string? ext = DetectRasterImageExtension(bytes);
            if (ext is null) return null;

            Directory.CreateDirectory(outputDir);
            var outPath = Path.Combine(outputDir, "preview" + ext);
            File.WriteAllBytes(outPath, bytes);
            return outPath;
        }
        catch
        {
            return null;
        }
    }

    private static string? DetectRasterImageExtension(byte[] data)
    {
        if (data.Length >= 8 &&
            data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
            return ".png";
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return ".jpg";
        if (data.Length >= 12 &&
            data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
            data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P')
            return ".webp";
        if (data.Length >= 4 && data[0] == 0x00 && data[1] == 0x00 && data[2] == 0x01 && data[3] == 0x00)
            return ".ico";
        return null;
    }

    public int SyncAllStartMenuShortcuts(string warExePath)
    {
        var root = GetAppsRootDirectory();
        if (!Directory.Exists(root)) return 0;

        int created = 0;
        foreach (var dir in Directory.GetDirectories(root))
        {
            try
            {
                var metaFile = Path.Combine(dir, "app.json");
                if (!File.Exists(metaFile)) continue;
                var record = JsonSerializer.Deserialize<SavedAppRecord>(File.ReadAllText(metaFile));
                if (record is null || string.IsNullOrWhiteSpace(record.PackageName) ||
                    AppRegistry.IsHiddenBackgroundPackage(record.PackageName)) continue;

                var hadShortcut = !string.IsNullOrWhiteSpace(record.StartMenuShortcutPath) &&
                                  File.Exists(record.StartMenuShortcutPath);
                var updated = EnsureStartMenuShortcut(record, warExePath);
                if (!hadShortcut && !string.IsNullOrWhiteSpace(updated.StartMenuShortcutPath) &&
                    File.Exists(updated.StartMenuShortcutPath))
                {
                    created++;
                }
            }
            catch (Exception ex)
            {
                _logger.Warn("AppIntegration", $"Could not sync Start Menu shortcut for '{dir}': {ex.Message}");
            }
        }
        return created;
    }

    private void SaveAppRecord(string appDir, string packageName, SavedAppRecord record)
    {
        try
        {
            var metaFile = Path.Combine(appDir, "app.json");
            var json = JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(metaFile, json);
        }
        catch (Exception ex)
        {
            _logger.Warn("AppIntegration", $"Could not persist app metadata for '{packageName}': {ex.Message}");
        }
    }

    public static SavedAppRecord? LoadAppRecord(string packageName)
    {
        try
        {
            var metaFile = Path.Combine(GetAppDirectory(packageName), "app.json");
            if (!File.Exists(metaFile)) return null;
            return JsonSerializer.Deserialize<SavedAppRecord>(File.ReadAllText(metaFile));
        }
        catch
        {
            return null;
        }
    }

    public void RemoveAppIntegration(string packageName)
    {
        try
        {
            var record = LoadAppRecord(packageName);
            if (record?.ShortcutPath is not null && File.Exists(record.ShortcutPath))
            {
                File.Delete(record.ShortcutPath);
            }

            var startMenuDir = GetStartMenuAppsDirectory();
            bool removedStartMenu = false;
            if (record?.StartMenuShortcutPath is not null && File.Exists(record.StartMenuShortcutPath))
            {
                File.Delete(record.StartMenuShortcutPath);
                removedStartMenu = true;
            }
            else if (record is not null)
            {
                var fallbackLink = Path.Combine(startMenuDir, GetShortcutFileName(record.ApplicationName, record.PackageName));
                if (File.Exists(fallbackLink))
                {
                    File.Delete(fallbackLink);
                    removedStartMenu = true;
                }
            }

            if (removedStartMenu && Directory.Exists(startMenuDir))
            {
                if (!Directory.EnumerateFileSystemEntries(startMenuDir).Any())
                {
                    Directory.Delete(startMenuDir, recursive: false);
                }
                NotifyShellDirChanged(startMenuDir);
            }

            var appDir = GetAppDirectory(packageName);
            if (Directory.Exists(appDir))
            {
                Directory.Delete(appDir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("AppIntegration", $"Cleanup failed for '{packageName}': {ex.Message}");
        }
    }

    public void LaunchWindowBrander(string appName, string? iconPath, int initialWaitSeconds = 30, string? packageName = null)
    {
        var helper = FindWindowHelperExe();
        if (helper is null)
        {
            _logger.Warn("AppIntegration", "war-window.exe not found; runtime window keeps its default title.");
            return;
        }

        var args = new List<string>
        {
            appName,
            iconPath ?? string.Empty,
            initialWaitSeconds.ToString()
        };
        if (!string.IsNullOrWhiteSpace(packageName))
        {
            args.Add(packageName);
        }
        var (rc, pid) = NativeBridge.SpawnProcess(helper, args, Path.GetDirectoryName(helper));
        if (rc == 0)
            _logger.Info("AppIntegration", $"Started window brander PID={pid} for '{appName}'.");
        else
            _logger.Warn("AppIntegration", $"Could not start window brander (error {rc}).");
    }

    public void MinimizeRuntimeWindow()
    {
        var helper = FindWindowHelperExe();
        if (helper is null) return;
        _ = NativeBridge.SpawnProcess(helper, ["--hide"], Path.GetDirectoryName(helper));
    }

    public void LaunchHotkeyWatcher(int initialWaitSeconds = 30)
    {
        var helper = FindWindowHelperExe();
        if (helper is null) return;
        var (rc, pid) = NativeBridge.SpawnProcess(helper, ["--hotkey-only", initialWaitSeconds.ToString()], Path.GetDirectoryName(helper));
        if (rc == 0)
            _logger.Info("AppIntegration", $"Started F1 AI keymap watcher PID={pid}.");
    }

    public void StopWindowBrander()
    {
        var helper = FindWindowHelperExe();
        if (helper is null) return;
        _ = NativeBridge.SpawnProcess(helper, ["--stop"], Path.GetDirectoryName(helper));
    }

    public void CloseRuntimeWindow()
    {
        var helper = FindWindowHelperExe();
        if (helper is null) return;
        _ = NativeBridge.SpawnProcess(helper, ["--close"], Path.GetDirectoryName(helper));
    }

    private string? ExtractIconAsIco(string apkPath, string entryPath, string outputIcoPath)
    {
        try
        {
            using var fs = new FileStream(apkPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
            var entry = archive.GetEntry(entryPath);
            if (entry is null || entry.Length <= 0 || entry.Length > 4 * 1024 * 1024)
                return null;

            using var ms = new MemoryStream();
            using (var es = entry.Open()) es.CopyTo(ms);
            return WritePngAsIco(ms.ToArray(), outputIcoPath);
        }
        catch (Exception ex)
        {
            _logger.Warn("AppIntegration", $"Icon extraction failed for '{entryPath}': {ex.Message}");
            return null;
        }
    }

    private static string? WritePngAsIco(byte[] png, string outputIcoPath)
    {
        if (png.Length < 24 || png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47)
            return null;

        int width = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        int height = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        if (width <= 0 || height <= 0 || width > 512 || height > 512)
            return null;

        // Write PNG-backed Windows ICO container (6-byte header + 16-byte directory + raw PNG).
        using var outStream = new FileStream(outputIcoPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(outStream);
        bw.Write((ushort)0);                  // reserved
        bw.Write((ushort)1);                  // type = icon
        bw.Write((ushort)1);                  // count = 1
        bw.Write((byte)(width >= 256 ? 0 : width));
        bw.Write((byte)(height >= 256 ? 0 : height));
        bw.Write((byte)0);                    // palette colors
        bw.Write((byte)0);                    // reserved
        bw.Write((ushort)1);                  // color planes
        bw.Write((ushort)32);                 // bits per pixel
        bw.Write((uint)png.Length);           // image byte length
        bw.Write((uint)22);                   // offset to image bytes
        bw.Write(png);
        return outputIcoPath;
    }

    private string? CreateDesktopShortcut(string appName, string packageName, string warExePath, string? iconPath, string? launchArgsOverride = null)
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
            return null;

        var linkPath = Path.Combine(desktop, GetShortcutFileName(appName, packageName));
        var created = CreateShortcut(linkPath, appName, packageName, warExePath, iconPath, launchArgsOverride);
        if (created is not null)
            _logger.Info("AppIntegration", $"Created desktop shortcut: {created}");
        return created;
    }

    private string? CreateStartMenuShortcut(string appName, string packageName, string warExePath, string? iconPath, string? launchArgsOverride = null)
    {
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        if (string.IsNullOrWhiteSpace(programs))
            return null;

        var startMenuDir = Path.Combine(programs, StartMenuFolderName);
        try
        {
            Directory.CreateDirectory(startMenuDir);
        }
        catch (Exception ex)
        {
            _logger.Warn("AppIntegration", $"Could not create Start Menu folder '{startMenuDir}': {ex.Message}");
            return null;
        }

        var linkPath = Path.Combine(startMenuDir, GetShortcutFileName(appName, packageName));
        var created = CreateShortcut(linkPath, appName, packageName, warExePath, iconPath, launchArgsOverride);
        if (created is not null)
        {
            NotifyShellDirChanged(startMenuDir);
            _logger.Info("AppIntegration", $"Created Start Menu shortcut: {created}");
        }
        return created;
    }

    private string? CreateShortcut(string linkPath, string appName, string packageName, string warExePath, string? iconPath, string? launchArgsOverride = null)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return null;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell is null) return null;

            dynamic shortcut = shell.CreateShortcut(linkPath);
            shortcut.TargetPath = Path.GetFullPath(warExePath);
            shortcut.Arguments = string.IsNullOrWhiteSpace(launchArgsOverride)
                ? $"--launch {packageName}"
                : launchArgsOverride;
            shortcut.WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(warExePath)) ?? AppContext.BaseDirectory;
            shortcut.Description = $"Launch {appName} with Win-Android Runtime (WAR)";
            shortcut.IconLocation = !string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath)
                ? $"{iconPath},0"
                : $"{Path.GetFullPath(warExePath)},0";
            shortcut.Save();
            return linkPath;
        }
        catch (Exception ex)
        {
            _logger.Warn("AppIntegration", $"Shortcut creation failed for '{appName}' ({linkPath}): {ex.Message}");
            return null;
        }
    }

    private static string GetShortcutFileName(string appName, string packageName)
    {
        var linkName = SanitizeName(appName);
        if (string.IsNullOrWhiteSpace(linkName)) linkName = SanitizeName(packageName);
        return linkName + ".lnk";
    }

    private static void NotifyShellDirChanged(string dirPath)
    {
        try
        {
            SHChangeNotify(ShcneUpdateDir, ShcnfPathW, dirPath, IntPtr.Zero);
        }
        catch
        {
        }
    }

    private static string? FindWindowHelperExe()
    {
        var candidate = Path.Combine(AppContext.BaseDirectory, "war-window.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    private static string SanitizeName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim().Trim('.');
        return cleaned.Length > 80 ? cleaned[..80] : cleaned;
    }
}
