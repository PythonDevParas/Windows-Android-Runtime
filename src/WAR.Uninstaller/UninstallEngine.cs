using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using WAR.Core;

namespace WAR.Uninstaller;

public sealed record InstalledPackageEntry(
    string PackageName,
    string DisplayName,
    string? VersionName,
    long EstimatedBytes,
    string? IconPath,
    string? ApkPath);

public sealed record UninstallOutcome(
    bool Success,
    string Message,
    IReadOnlyList<string> RemovedItems,
    IReadOnlyList<string> RemainingItems);

/// <summary>
/// Scans and completely removes Android apps installed inside .\Android.engine\storage
/// (or configured Tinydroid data directory), along with WAR metadata, Desktop shortcuts,
/// and Start Menu shortcuts.
/// </summary>
public sealed class UninstallEngine
{
    private static readonly Regex SafePackageRegex =
        new(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$", RegexOptions.Compiled);

    private static readonly HashSet<string> ProtectedPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "id.tinydroid.home"
    };

    private const uint ShcneUpdateDir = 0x00001000;
    private const uint ShcnfPathW = 0x0005;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, string dwItem1, IntPtr dwItem2);

    private readonly RuntimeManager _runtimeManager;
    private readonly AppIntegrationManager _appIntegration;
    private readonly Logger _logger;

    public UninstallEngine(RuntimeManager runtimeManager, AppIntegrationManager appIntegration, Logger logger)
    {
        _runtimeManager = runtimeManager;
        _appIntegration = appIntegration;
        _logger = logger;
    }

    public string ResolveStorageDirectory()
    {
        var det = _runtimeManager.ActiveRuntime.DetectRuntime();
        if (!string.IsNullOrWhiteSpace(det.DataDirectoryPath) && Directory.Exists(det.DataDirectoryPath))
        {
            return Path.GetFullPath(det.DataDirectoryPath);
        }

        // Direct relative fallback matching .\Android.engine\storage next to WAR-Uninstaller.exe.
        var baseDir = AppContext.BaseDirectory;
        var embedded = Path.GetFullPath(Path.Combine(baseDir, "Android.engine", "storage"));
        if (Directory.Exists(embedded)) return embedded;

        var parentEmbedded = Path.GetFullPath(Path.Combine(baseDir, "..", "Android.engine", "storage"));
        if (Directory.Exists(parentEmbedded)) return parentEmbedded;

        return embedded;
    }

    public IReadOnlyList<InstalledPackageEntry> ScanInstalledApps(string storageDir)
    {
        var apps = new Dictionary<string, InstalledPackageEntry>(StringComparer.OrdinalIgnoreCase);

        // 1. Primary source: Tinydroid's verified app registry under storage\data\system\apps\
        //    Supports both single APKs (data-app-<pkg>.apk.txt) and split-APK bundles
        //    (data-app-<pkg>.txt, e.g. apps installed from Aurora Store).
        var sysAppsDir = Path.Combine(storageDir, "data", "system", "apps");
        if (Directory.Exists(sysAppsDir))
        {
            foreach (var txtFile in Directory.GetFiles(sysAppsDir, "data-app-*.txt", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var parsed = AppRegistry.TryParseTinydroidMetadataFile(txtFile);
                    if (parsed is null) continue;
                    var (pkg, displayName, _, ver) = parsed.Value;
                    if (!IsUserPackage(pkg)) continue;

                    var version = string.IsNullOrWhiteSpace(ver) ? null : ver;
                    var singleApkPath = Path.Combine(storageDir, "data", "app", $"{pkg}.apk");
                    var splitApkDir = Path.Combine(storageDir, "data", "app", pkg);
                    string? apkPath = File.Exists(singleApkPath)
                        ? singleApkPath
                        : (Directory.Exists(splitApkDir) ? splitApkDir : null);

                    var warRec = AppIntegrationManager.LoadAppRecord(pkg);
                    var pngIcon = AppRegistry.ResolveTinydroidIconPng(sysAppsDir, pkg);
                    string? iconPath = warRec?.IconPath is not null && File.Exists(warRec.IconPath)
                        ? warRec.IconPath
                        : pngIcon;

                    var size = EstimateAppBytes(storageDir, pkg, apkPath);
                    apps[pkg] = new InstalledPackageEntry(pkg, displayName, version, size, iconPath, apkPath);
                }
                catch (Exception ex)
                {
                    _logger.Warn("Uninstaller", $"Skipping metadata file '{txtFile}': {ex.Message}");
                }
            }
        }

        // 2. Also scan storage\data\app\*.apk and split-APK folders storage\data\app\<pkg>\
        //    for apps without a registry txt file yet.
        var dataAppDir = Path.Combine(storageDir, "data", "app");
        if (Directory.Exists(dataAppDir))
        {
            foreach (var apkFile in Directory.GetFiles(dataAppDir, "*.apk", SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(apkFile);
                if (fileName.StartsWith('.')) continue;
                var pkg = Path.GetFileNameWithoutExtension(fileName);
                if (!IsUserPackage(pkg) || apps.ContainsKey(pkg)) continue;

                var warRec = AppIntegrationManager.LoadAppRecord(pkg);
                var pngIcon = AppRegistry.ResolveTinydroidIconPng(sysAppsDir, pkg);
                string? iconPath = warRec?.IconPath is not null && File.Exists(warRec.IconPath)
                    ? warRec.IconPath
                    : pngIcon;

                var size = EstimateAppBytes(storageDir, pkg, apkFile);
                apps[pkg] = new InstalledPackageEntry(
                    pkg,
                    warRec?.ApplicationName ?? pkg,
                    null,
                    size,
                    iconPath,
                    apkFile);
            }

            foreach (var dir in Directory.GetDirectories(dataAppDir))
            {
                var pkg = Path.GetFileName(dir);
                if (!IsUserPackage(pkg) || apps.ContainsKey(pkg)) continue;

                var warRec = AppIntegrationManager.LoadAppRecord(pkg);
                var pngIcon = AppRegistry.ResolveTinydroidIconPng(sysAppsDir, pkg);
                string? iconPath = warRec?.IconPath is not null && File.Exists(warRec.IconPath)
                    ? warRec.IconPath
                    : pngIcon;

                var size = EstimateAppBytes(storageDir, pkg, dir);
                apps[pkg] = new InstalledPackageEntry(
                    pkg,
                    warRec?.ApplicationName ?? pkg,
                    null,
                    size,
                    iconPath,
                    dir);
            }
        }

        // 3. Catch leftover WAR app integration records (e.g. shortcuts/icons after manual APK deletion).
        var warAppsRoot = AppIntegrationManager.GetAppsRootDirectory();
        if (Directory.Exists(warAppsRoot))
        {
            foreach (var dir in Directory.GetDirectories(warAppsRoot))
            {
                var pkg = Path.GetFileName(dir);
                if (!IsUserPackage(pkg) || apps.ContainsKey(pkg)) continue;
                var warRec = AppIntegrationManager.LoadAppRecord(pkg);
                if (warRec is null) continue;

                var iconPath = warRec.IconPath is not null && File.Exists(warRec.IconPath) ? warRec.IconPath : null;
                apps[pkg] = new InstalledPackageEntry(
                    warRec.PackageName,
                    warRec.ApplicationName,
                    null,
                    EstimateAppBytes(storageDir, warRec.PackageName, null),
                    iconPath,
                    null);
            }
        }

        return apps.Values
            .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.PackageName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<UninstallOutcome> UninstallCompletelyAsync(
        InstalledPackageEntry entry,
        string storageDir,
        CancellationToken cancellationToken = default)
    {
        var pkg = entry.PackageName;
        if (!IsUserPackage(pkg))
        {
            return new UninstallOutcome(false, $"Package '{pkg}' is protected or invalid.", [], [pkg]);
        }

        var removed = new List<string>();
        var remaining = new List<string>();

        // Snapshot shortcut locations before deleting app.json.
        var warRecord = AppIntegrationManager.LoadAppRecord(pkg);
        var shortcutCandidates = CollectShortcutCandidates(entry, warRecord);

        // 1. If TinyDroid is currently running, ask it to uninstall via ADB first so its memory state is clean.
        var runtime = _runtimeManager.ActiveRuntime;
        try
        {
            if (runtime.IsRuntimeRunning())
            {
                _logger.Info("Uninstaller", $"Runtime is active; invoking ADB uninstall for '{pkg}'.");
                var conn = await runtime.ConnectADB(cancellationToken);
                if (conn.Success)
                {
                    var adbRes = await runtime.UninstallApplication(pkg, cancellationToken);
                    _logger.Info("Uninstaller", $"ADB uninstall result for '{pkg}': success={adbRes.Success}, msg={adbRes.UserMessage}");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Uninstaller", $"ADB uninstall step skipped/failed for '{pkg}': {ex.Message}");
        }

        // 2. Remove all leftover APK, app data, cache, native lib, metadata, and OBB paths from storageDir.
        var storageTargets = CollectStorageTargets(storageDir, pkg);
        foreach (var path in storageTargets)
        {
            try
            {
                if (File.Exists(path))
                {
                    ClearReadOnlyAttribute(path);
                    File.Delete(path);
                    removed.Add(path);
                }
                else if (Directory.Exists(path))
                {
                    ClearReadOnlyRecursive(path);
                    Directory.Delete(path, recursive: true);
                    removed.Add(path);
                }
            }
            catch (Exception ex)
            {
                _logger.Warn("Uninstaller", $"Could not delete '{path}': {ex.Message}");
                remaining.Add(path);
            }
        }

        // 3. Remove SQLite registry entry, WAR metadata, icon, Desktop shortcut, and Start Menu shortcut.
        AppRegistry.Remove(pkg);
        _appIntegration.RemoveAppIntegration(pkg);

        foreach (var lnk in shortcutCandidates)
        {
            try
            {
                if (File.Exists(lnk))
                {
                    File.Delete(lnk);
                    removed.Add(lnk);
                }
            }
            catch (Exception ex)
            {
                _logger.Warn("Uninstaller", $"Could not remove shortcut '{lnk}': {ex.Message}");
                remaining.Add(lnk);
            }
        }

        // Clean empty Start Menu "WAR Apps" folder and notify Windows Shell.
        try
        {
            var startMenuDir = AppIntegrationManager.GetStartMenuAppsDirectory();
            if (Directory.Exists(startMenuDir))
            {
                if (!Directory.EnumerateFileSystemEntries(startMenuDir).Any())
                {
                    Directory.Delete(startMenuDir, recursive: false);
                }
                SHChangeNotify(ShcneUpdateDir, ShcnfPathW, startMenuDir, IntPtr.Zero);
            }
        }
        catch
        {
        }

        // 4. Verify complete deletion.
        var warAppDir = AppIntegrationManager.GetAppDirectory(pkg);
        foreach (var path in CollectStorageTargets(storageDir, pkg)
                     .Concat(shortcutCandidates)
                     .Append(warAppDir)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                if (!remaining.Contains(path, StringComparer.OrdinalIgnoreCase))
                    remaining.Add(path);
            }
        }

        if (remaining.Count > 0)
        {
            _logger.Warn("Uninstaller", $"Incomplete uninstall for '{pkg}': {remaining.Count} item(s) remain.");
            return new UninstallOutcome(
                false,
                $"Some files for '{entry.DisplayName}' could not be deleted (close the running Android app and try again):\n\n" +
                string.Join("\n", remaining.Take(8)),
                removed,
                remaining);
        }

        _logger.Info("Uninstaller", $"Verified complete uninstall of '{entry.DisplayName}' ({pkg}).");
        return new UninstallOutcome(true, "Uninstalled Completely", removed, []);
    }

    public static List<string> CollectStorageTargets(string storageDir, string pkg)
    {
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(storageDir) || !IsUserPackage(pkg))
            return [];

        void Add(params string[] parts)
        {
            var p = Path.Combine(new[] { storageDir }.Concat(parts).ToArray());
            targets.Add(p);
        }

        // APK & split directories (strict match so uninstalling com.foo never touches com.foo.bar)
        Add("data", "app", $"{pkg}.apk");
        Add("data", "app", pkg);
        var dataAppDir = Path.Combine(storageDir, "data", "app");
        if (Directory.Exists(dataAppDir))
        {
            foreach (var match in Directory.GetFileSystemEntries(dataAppDir, $"{pkg}-*"))
                targets.Add(match);
            foreach (var match in Directory.GetFileSystemEntries(dataAppDir, $"{pkg}.apk.*"))
                targets.Add(match);
        }

        // Native libs, data, cache, device-encrypted storage, keys, jobs, state
        Add("data", "app-lib", pkg);
        Add("data", "data", pkg);
        Add("data", "user", "0", pkg);
        Add("data", "user_de", "0", pkg);
        Add("data", "cache", pkg);
        Add("data", "system", "jobs", pkg);
        Add("data", "system", "state", pkg);
        Add("data", "system", "keys", pkg);

        // Tinydroid per-app metadata & cached icon files (both single-APK data-app-<pkg>.apk.*
        // and split-bundle data-app-<pkg>.{txt,png,act,from,ram}, strictly avoiding com.foo.bar collisions).
        var sysAppsDir = Path.Combine(storageDir, "data", "system", "apps");
        if (Directory.Exists(sysAppsDir))
        {
            var exactMeta = Path.Combine(sysAppsDir, $"data-app-{pkg}.apk");
            if (File.Exists(exactMeta)) targets.Add(exactMeta);
            foreach (var match in Directory.GetFiles(sysAppsDir, $"data-app-{pkg}.apk.*"))
                targets.Add(match);
            foreach (var ext in new[] { "txt", "png", "act", "from", "ram" })
            {
                var sidecar = Path.Combine(sysAppsDir, $"data-app-{pkg}.{ext}");
                if (File.Exists(sidecar)) targets.Add(sidecar);
            }
        }

        // Emulated Android external data & OBB folders
        Add("storage", "emulated", "0", "Android", "data", pkg);
        Add("storage", "emulated", "0", "Android", "obb", pkg);
        Add("sdcard", "Android", "data", pkg);
        Add("sdcard", "Android", "obb", pkg);

        return targets.ToList();
    }

    private static List<string> CollectShortcutCandidates(InstalledPackageEntry entry, SavedAppRecord? record)
    {
        var list = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(record?.ShortcutPath)) list.Add(record.ShortcutPath);
        if (!string.IsNullOrWhiteSpace(record?.StartMenuShortcutPath)) list.Add(record.StartMenuShortcutPath);

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var startMenu = AppIntegrationManager.GetStartMenuAppsDirectory();
        foreach (var rawName in new[] { entry.DisplayName, record?.ApplicationName, entry.PackageName })
        {
            if (string.IsNullOrWhiteSpace(rawName)) continue;
            var fileName = SanitizeFileName(rawName) + ".lnk";
            if (!string.IsNullOrWhiteSpace(desktop)) list.Add(Path.Combine(desktop, fileName));
            if (!string.IsNullOrWhiteSpace(startMenu)) list.Add(Path.Combine(startMenu, fileName));
        }

        return list.ToList();
    }

    private static long EstimateAppBytes(string storageDir, string pkg, string? apkPath)
    {
        long total = 0;
        if (!string.IsNullOrWhiteSpace(apkPath))
        {
            if (File.Exists(apkPath))
            {
                try { total += new FileInfo(apkPath).Length; } catch { }
            }
            else if (Directory.Exists(apkPath))
            {
                try
                {
                    total += Directory.EnumerateFiles(apkPath, "*", SearchOption.AllDirectories)
                        .Take(500)
                        .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
                }
                catch
                {
                }
            }
        }
        foreach (var dir in new[]
        {
            Path.Combine(storageDir, "data", "app-lib", pkg),
            Path.Combine(storageDir, "data", "user", "0", pkg),
            Path.Combine(storageDir, "storage", "emulated", "0", "Android", "obb", pkg),
            Path.Combine(storageDir, "storage", "emulated", "0", "Android", "data", pkg)
        })
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                total += Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                    .Take(500)
                    .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
            }
            catch
            {
            }
        }
        return total;
    }

    private static bool IsUserPackage(string? pkg) =>
        !string.IsNullOrWhiteSpace(pkg) &&
        SafePackageRegex.IsMatch(pkg) &&
        !ProtectedPackages.Contains(pkg);

    private static string SanitizeFileName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim().Trim('.');
        return cleaned.Length > 80 ? cleaned[..80] : cleaned;
    }

    private static void ClearReadOnlyAttribute(string filePath)
    {
        try
        {
            var attrs = File.GetAttributes(filePath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
        }
        catch
        {
        }
    }

    private static void ClearReadOnlyRecursive(string dirPath)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories))
                ClearReadOnlyAttribute(f);
        }
        catch
        {
        }
    }
}
