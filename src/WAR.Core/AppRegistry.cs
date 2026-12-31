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
                        if (string.Equals(p.PackageName, "id.tinydroid.home", StringComparison.OrdinalIgnoreCase)) continue;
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

        // 2. Also read TinyDroid's on-disk app registry (data\system\apps\data-app-*.apk.txt)
        //    so sync works offline without starting the Android runtime.
        var det = runtime.DetectRuntime();
        if (!string.IsNullOrWhiteSpace(det.DataDirectoryPath))
        {
            var sysAppsDir = Path.Combine(det.DataDirectoryPath, "data", "system", "apps");
            if (Directory.Exists(sysAppsDir))
            {
                foreach (var txtFile in Directory.GetFiles(sysAppsDir, "data-app-*.apk.txt", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var lines = File.ReadAllLines(txtFile);
                        if (lines.Length < 3) continue;
                        var pkg = lines[1].Trim();
                        if (string.IsNullOrWhiteSpace(pkg) ||
                            string.Equals(pkg, "id.tinydroid.home", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var name = string.IsNullOrWhiteSpace(lines[2]) ? pkg : lines[2].Trim();
                        var act = lines.Length >= 4 && !string.IsNullOrWhiteSpace(lines[3]) ? lines[3].Trim() : null;
                        var ver = lines.Length >= 5 && !string.IsNullOrWhiteSpace(lines[4]) ? lines[4].Trim() : string.Empty;
                        var pngPath = Path.Combine(sysAppsDir, $"data-app-{pkg}.apk.png");
                        var warRec = AppIntegrationManager.LoadAppRecord(pkg);
                        var icon = warRec?.IconPath is not null && File.Exists(warRec.IconPath)
                            ? warRec.IconPath
                            : (File.Exists(pngPath) ? pngPath : null);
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

            // Ensure Start Menu shortcut exists for every synced app.
            var saved = AppIntegrationManager.LoadAppRecord(pkg) ?? new SavedAppRecord(
                pkg,
                info.Name,
                info.Activity,
                info.IconPath,
                null,
                null);
            var hadStartMenu = !string.IsNullOrWhiteSpace(saved.StartMenuShortcutPath) &&
                               File.Exists(saved.StartMenuShortcutPath);
            var after = integration.EnsureStartMenuShortcut(saved, warExePath);
            if (!hadStartMenu && !string.IsNullOrWhiteSpace(after.StartMenuShortcutPath) &&
                File.Exists(after.StartMenuShortcutPath))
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
}
