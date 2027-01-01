using System.Text.Json;
using System.Text.Json.Serialization;
using WAR.Core.Models;
using WAR.Runtime.Adapters;

namespace WAR.Core;

public sealed class AppRegistryEntry
{
    [JsonPropertyName("package_id")]
    public string PackageId { get; set; } = string.Empty;

    [JsonPropertyName("application_name")]
    public string ApplicationName { get; set; } = string.Empty;

    [JsonPropertyName("application_version")]
    public string ApplicationVersion { get; set; } = string.Empty;

    [JsonPropertyName("icon_path")]
    public string IconPath { get; set; } = string.Empty;

    [JsonPropertyName("install_date")]
    public string InstallDate { get; set; } = string.Empty;

    [JsonPropertyName("last_updated")]
    public string LastUpdated { get; set; } = string.Empty;

    [JsonPropertyName("launch_activity")]
    public string LaunchActivity { get; set; } = string.Empty;

    [JsonPropertyName("installation_source")]
    public string InstallationSource { get; set; } = "local_apk";
}

public sealed record RegistrySyncReport(
    int AddedCount,
    int UpdatedCount,
    int RemovedCount,
    int RestoredShortcutsCount,
    IReadOnlyList<string> Notes);

/// <summary>
/// Manages WAR's SQLite application registry (apps\registry.db) via Windows'
/// built-in winsqlite3.dll (wrapped by WAR.Native.dll) and synchronizes it
/// on demand with the Android runtime's package manager.
/// </summary>
public static class AppRegistry
{
    public const string AuroraStorePackageId = "com.aurora.store";
    public const string FakeStorePackageId = "com.android.vending";
    public const string GmsCorePackageId = "com.google.android.gms";

    public static readonly string[] HiddenBackgroundPackages =
    [
        FakeStorePackageId,
        GmsCorePackageId,
        "com.google.android.gsf",
        "org.microg.gms"
    ];

    public static bool IsHiddenBackgroundPackage(string? packageId) =>
        !string.IsNullOrWhiteSpace(packageId) &&
        HiddenBackgroundPackages.Contains(packageId, StringComparer.OrdinalIgnoreCase);

    public static string GetDatabasePath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WAR",
            "apps",
            "registry.db");

    public static bool EnsureInitialized()
    {
        try
        {
            return NativeBridge.RegistryInit(GetDatabasePath()) == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool UpsertFromInstall(
        ApkMetadata apk,
        string? iconPath,
        string? launchActivity,
        string source = "local_apk")
    {
        var now = DateTime.UtcNow.ToString("O");
        try
        {
            return NativeBridge.RegistryUpsert(
                GetDatabasePath(),
                apk.PackageName,
                apk.ApplicationName,
                apk.VersionName,
                iconPath,
                now,
                now,
                launchActivity ?? apk.LaunchActivity,
                source) == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool UpsertEntry(AppRegistryEntry entry)
    {
        var now = DateTime.UtcNow.ToString("O");
        try
        {
            return NativeBridge.RegistryUpsert(
                GetDatabasePath(),
                entry.PackageId,
                entry.ApplicationName,
                entry.ApplicationVersion,
                entry.IconPath,
                string.IsNullOrWhiteSpace(entry.InstallDate) ? now : entry.InstallDate,
                string.IsNullOrWhiteSpace(entry.LastUpdated) ? now : entry.LastUpdated,
                entry.LaunchActivity,
                string.IsNullOrWhiteSpace(entry.InstallationSource) ? "runtime_sync" : entry.InstallationSource) == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool Remove(string packageId)
    {
        try
        {
            return NativeBridge.RegistryRemove(GetDatabasePath(), packageId) == 0;
        }
        catch
        {
            return false;
        }
    }

    public static IReadOnlyList<AppRegistryEntry> ListAll()
    {
        try
        {
            var (rc, json) = NativeBridge.RegistryListJson(GetDatabasePath());
            if (rc != 0 || string.IsNullOrWhiteSpace(json)) return [];
            return JsonSerializer.Deserialize<List<AppRegistryEntry>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// One-shot synchronization between registry.db, TinyDroid's storage metadata /
    /// live package manager, and Windows Desktop + Start Menu shortcuts.
    /// No permanent background polling service is used.
    /// </summary>
    public static async Task<RegistrySyncReport> SyncWithRuntimeAsync(
        IAndroidRuntime runtime,
        AppIntegrationManager integration,
        string warExePath,
        Logger logger,
        CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        var existing = ListAll().ToDictionary(e => e.PackageId, StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();
        int added = 0, updated = 0, removed = 0, restored = 0;

        var discovered = new Dictionary<string, (string Name, string Version, string? Activity, string? IconPath)>(StringComparer.OrdinalIgnoreCase);

        // 1. Query live runtime package manager when running.
        if (runtime.IsRuntimeRunning())
        {
            var conn = await runtime.ConnectADB(cancellationToken);
            if (conn.Success)
            {
                var pmList = await runtime.GetInstalledApplications(cancellationToken);
                if (pmList.Success && pmList.Value is not null)
                {
                    foreach (var p in pmList.Value)
                    {
                        if (string.Equals(p.PackageName, "id.tinydroid.home", StringComparison.OrdinalIgnoreCase) ||
                            IsHiddenBackgroundPackage(p.PackageName)) continue;
                        var saved = AppIntegrationManager.LoadAppRecord(p.PackageName);
                        discovered[p.PackageName] = (
                            saved?.ApplicationName ?? p.PackageName,
                            p.VersionName ?? string.Empty,
                            p.LaunchActivity ?? saved?.LaunchActivity,
                            saved?.IconPath);
                    }
                }
            }
        }

        // 2. Also read TinyDroid's on-disk app registry for both single APKs
        //    (data\system\apps\data-app-<pkg>.apk.txt) and split-APK bundles
        //    (data\system\apps\data-app-<pkg>.txt, e.g. apps installed by Aurora Store)
        //    so sync works offline without starting the Android runtime.
        var det = runtime.DetectRuntime();
        if (!string.IsNullOrWhiteSpace(det.DataDirectoryPath))
        {
            var sysAppsDir = Path.Combine(det.DataDirectoryPath, "data", "system", "apps");
            if (Directory.Exists(sysAppsDir))
            {
                foreach (var txtFile in Directory.GetFiles(sysAppsDir, "data-app-*.txt", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var parsed = TryParseTinydroidMetadataFile(txtFile);
                        if (parsed is null) continue;
                        var (pkg, name, act, ver) = parsed.Value;
                        if (string.Equals(pkg, "id.tinydroid.home", StringComparison.OrdinalIgnoreCase) ||
                            IsHiddenBackgroundPackage(pkg))
                            continue;

                        var pngPath = ResolveTinydroidIconPng(sysAppsDir, pkg);
                        var warRec = AppIntegrationManager.LoadAppRecord(pkg);
                        string? icon = null;
                        if (!string.IsNullOrWhiteSpace(warRec?.IconPath) &&
                            File.Exists(warRec.IconPath) &&
                            warRec.IconPath.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
                        {
                            icon = warRec.IconPath;
                        }
                        else if (!string.IsNullOrWhiteSpace(pngPath))
                        {
                            var targetIco = Path.Combine(AppIntegrationManager.GetAppDirectory(pkg), "icon.ico");
                            icon = AppIntegrationManager.ConvertPngToIcoFile(pngPath, targetIco) ?? pngPath;
                        }
                        else if (!string.IsNullOrWhiteSpace(warRec?.IconPath) && File.Exists(warRec.IconPath))
                        {
                            icon = warRec.IconPath;
                        }
                        discovered[pkg] = (name, ver, act ?? warRec?.LaunchActivity, icon);
                    }
                    catch (Exception ex)
                    {
                        notes.Add($"Skipped '{Path.GetFileName(txtFile)}': {ex.Message}");
                    }
                }
            }
        }

        // 3. Upsert newly discovered or updated apps & restore missing shortcuts.
        var now = DateTime.UtcNow.ToString("O");
        foreach (var (pkg, info) in discovered)
        {
            bool isNew = !existing.TryGetValue(pkg, out var prev);
            bool changed = !isNew && prev is not null &&
                           (!string.Equals(prev.ApplicationName, info.Name, StringComparison.Ordinal) ||
                            (!string.IsNullOrEmpty(info.Version) && !string.Equals(prev.ApplicationVersion, info.Version, StringComparison.Ordinal)) ||
                            (!string.IsNullOrEmpty(info.Activity) && !string.Equals(prev.LaunchActivity, info.Activity, StringComparison.Ordinal)));

            var source = prev?.InstallationSource;
            if (string.IsNullOrWhiteSpace(source))
            {
                source = string.Equals(pkg, "com.aurora.store", StringComparison.OrdinalIgnoreCase)
                    ? "aurora_official"
                    : (discovered.ContainsKey("com.aurora.store") ? "aurora_or_runtime" : "runtime_sync");
            }

            if (isNew || changed)
            {
                UpsertEntry(new AppRegistryEntry
                {
                    PackageId = pkg,
                    ApplicationName = info.Name,
                    ApplicationVersion = info.Version,
                    IconPath = info.IconPath ?? prev?.IconPath ?? string.Empty,
                    InstallDate = prev?.InstallDate ?? now,
                    LastUpdated = now,
                    LaunchActivity = info.Activity ?? prev?.LaunchActivity ?? string.Empty,
                    InstallationSource = source
                });
                if (isNew) added++;
                else updated++;
            }

            // Ensure both Desktop and Start Menu shortcuts exist for every synced app,
            // preserving Aurora Store's '--aurora' launch flag.
            var existingRec = AppIntegrationManager.LoadAppRecord(pkg);
            var saved = existingRec is null
                ? new SavedAppRecord(pkg, info.Name, info.Activity, info.IconPath, null, null)
                : existingRec with
                {
                    ApplicationName = info.Name,
                    LaunchActivity = info.Activity ?? existingRec.LaunchActivity,
                    IconPath = info.IconPath ?? existingRec.IconPath
                };
            var launchArgs = string.Equals(pkg, AuroraStorePackageId, StringComparison.OrdinalIgnoreCase)
                ? "--aurora"
                : null;
            var hadDesktop = !string.IsNullOrWhiteSpace(saved.ShortcutPath) &&
                             File.Exists(saved.ShortcutPath);
            var hadStartMenu = !string.IsNullOrWhiteSpace(saved.StartMenuShortcutPath) &&
                               File.Exists(saved.StartMenuShortcutPath);
            var after = integration.EnsureAppShortcuts(
                saved,
                warExePath,
                createDesktopShortcut: true,
                launchArgsOverride: launchArgs);
            if ((!hadDesktop && !string.IsNullOrWhiteSpace(after.ShortcutPath) && File.Exists(after.ShortcutPath)) ||
                (!hadStartMenu && !string.IsNullOrWhiteSpace(after.StartMenuShortcutPath) && File.Exists(after.StartMenuShortcutPath)))
            {
                restored++;
            }
        }

        // 4. Prune entries no longer present in the runtime (only when we scanned a valid runtime dir).
        if (!string.IsNullOrWhiteSpace(det.DataDirectoryPath) && Directory.Exists(det.DataDirectoryPath))
        {
            foreach (var oldPkg in existing.Keys)
            {
                if (!discovered.ContainsKey(oldPkg))
                {
                    Remove(oldPkg);
                    removed++;
                    notes.Add($"Removed stale registry entry '{oldPkg}' (no longer installed).");
                }
            }
        }

        logger.Info("AppRegistry",
            $"Sync complete: added={added}, updated={updated}, removed={removed}, restored_shortcuts={restored}.");
        return new RegistrySyncReport(added, updated, removed, restored, notes);
    }

    public static (string PackageName, string ApplicationName, string? LaunchActivity, string VersionName)? TryParseTinydroidMetadataFile(string txtFile)
    {
        var lines = File.ReadAllLines(txtFile);
        if (lines.Length < 3) return null;
        var pkg = lines[1].Trim();
        if (string.IsNullOrWhiteSpace(pkg)) return null;

        var name = string.IsNullOrWhiteSpace(lines[2]) ? pkg : lines[2].Trim();
        var act = lines.Length >= 4 && !string.IsNullOrWhiteSpace(lines[3]) ? lines[3].Trim() : null;
        var ver = lines.Length >= 5 && !string.IsNullOrWhiteSpace(lines[4]) ? lines[4].Trim() : string.Empty;
        return (pkg, name, act, ver);
    }

    public static string? ResolveTinydroidIconPng(string sysAppsDir, string packageName)
    {
        var splitPng = Path.Combine(sysAppsDir, $"data-app-{packageName}.png");
        if (File.Exists(splitPng)) return splitPng;
        var singlePng = Path.Combine(sysAppsDir, $"data-app-{packageName}.apk.png");
        if (File.Exists(singlePng)) return singlePng;
        return null;
    }

    /// <summary>
    /// Scoped, zero-idle-footprint watcher used only during an active Aurora Store
    /// session. Automatically detects apps installed inside TinyDroid (both single
    /// APK and split-APK formats), registers them in SQLite, extracts ICO icons,
    /// and creates Desktop + Start Menu shortcuts. Exits immediately once TinyDroid
    /// closes (no permanent background service).
    /// </summary>
    public static async Task WatchAndSyncWhileRuntimeRunsAsync(
        IAndroidRuntime runtime,
        AppIntegrationManager integration,
        string warExePath,
        Logger logger,
        CancellationToken cancellationToken = default)
    {
        using var watcherMutex = new Mutex(initiallyOwned: true, @"Local\WAR.StoreSyncWatcher", out bool acquired);
        if (!acquired)
        {
            logger.Info("AppRegistry", "Store sync watcher is already active for this runtime session.");
            return;
        }

        try
        {
            // Immediate sync catches apps installed before this session started.
            await SyncWithRuntimeAsync(runtime, integration, warExePath, logger, cancellationToken);

            var det = runtime.DetectRuntime();
            if (string.IsNullOrWhiteSpace(det.DataDirectoryPath))
                return;

            var sysAppsDir = Path.Combine(det.DataDirectoryPath, "data", "system", "apps");
            FileSystemWatcher? txtWatcher = null;
            FileSystemWatcher? pngWatcher = null;
            long lastChangeTicks = 0;
            int dirty = 0;

            void MarkDirty(object sender, FileSystemEventArgs e)
            {
                Interlocked.Exchange(ref lastChangeTicks, Environment.TickCount64);
                Interlocked.Exchange(ref dirty, 1);
            }

            void EnsureWatchers()
            {
                if (txtWatcher is not null || !Directory.Exists(sysAppsDir)) return;
                try
                {
                    txtWatcher = new FileSystemWatcher(sysAppsDir, "data-app-*.txt")
                    {
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        IncludeSubdirectories = false,
                        EnableRaisingEvents = true
                    };
                    txtWatcher.Created += MarkDirty;
                    txtWatcher.Changed += MarkDirty;
                    txtWatcher.Renamed += MarkDirty;

                    pngWatcher = new FileSystemWatcher(sysAppsDir, "data-app-*.png")
                    {
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        IncludeSubdirectories = false,
                        EnableRaisingEvents = true
                    };
                    pngWatcher.Created += MarkDirty;
                    pngWatcher.Changed += MarkDirty;
                    pngWatcher.Renamed += MarkDirty;
                }
                catch (Exception ex)
                {
                    logger.Warn("AppRegistry", $"Could not attach app metadata watcher: {ex.Message}");
                }
            }

            try
            {
                EnsureWatchers();
                while (!cancellationToken.IsCancellationRequested && runtime.IsRuntimeRunning())
                {
                    EnsureWatchers();
                    await Task.Delay(1500, cancellationToken);

                    if (Volatile.Read(ref dirty) == 1 &&
                        Environment.TickCount64 - Interlocked.Read(ref lastChangeTicks) >= 1200)
                    {
                        Interlocked.Exchange(ref dirty, 0);
                        await SyncWithRuntimeAsync(runtime, integration, warExePath, logger, cancellationToken);
                    }
                }

                if (!cancellationToken.IsCancellationRequested)
                {
                    // Final pass after TinyDroid exits so late writes are never missed.
                    await SyncWithRuntimeAsync(runtime, integration, warExePath, logger, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                txtWatcher?.Dispose();
                pngWatcher?.Dispose();
            }
        }
        finally
        {
            try { watcherMutex.ReleaseMutex(); } catch { }
        }
    }
}
