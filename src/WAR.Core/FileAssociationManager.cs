using System.Runtime.InteropServices;
using Microsoft.Win32;
using WAR.Core.Models;

namespace WAR.Core;

/// <summary>
/// Per-user Windows Registry Android package file associations (HKCU\Software\Classes)
/// for .apk, .xapk, .apks, and .apkm.
/// Requires NO administrator privileges, quotes "%1" safely for paths with spaces,
/// never associates packages directly with Python, and supports repair & clean uninstall.
/// </summary>
public static class FileAssociationManager
{
    public const string ExtensionKey = @"Software\Classes\.apk";
    public const string ProgId = "WAR.APK";
    public const string ProgIdKey = @"Software\Classes\WAR.APK";
    public const string AppRegKey = @"Software\RegisteredApplications";
    public const string CapabilitiesKey = @"Software\WAR\Capabilities";

    public static readonly (string Extension, string ProgId, string Description)[] SupportedAssociations =
    [
        (".apk", "WAR.APK", "Android Application Package"),
        (".xapk", "WAR.XAPK", "Android XAPK Bundle"),
        (".apks", "WAR.APKS", "Android Split APK Set"),
        (".apkm", "WAR.APKM", "Android Split APK Bundle")
    ];

    private const uint ShcneAssocChanged = 0x08000000;
    private const uint ShcnfIdList = 0x0000;

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    public static OperationResult RegisterApkAssociation(string warExePath, bool setAsDefaultWithConsent)
    {
        if (string.IsNullOrWhiteSpace(warExePath) || !File.Exists(warExePath))
        {
            return OperationResult.Fail("EXE_MISSING", "WAR.exe path could not be found for file association.");
        }

        var fullExe = Path.GetFullPath(warExePath);
        if (fullExe.EndsWith("python.exe", StringComparison.OrdinalIgnoreCase) ||
            fullExe.EndsWith("pythonw.exe", StringComparison.OrdinalIgnoreCase))
        {
            return OperationResult.Fail("INVALID_HANDLER", "Android package files must be associated with WAR.exe, never Python directly.");
        }

        try
        {
            var exeDir = Path.GetDirectoryName(fullExe) ?? AppContext.BaseDirectory;
            var apkIcoCandidate = Path.Combine(exeDir, "icon", "APK.ico");
            var defaultIconValue = File.Exists(apkIcoCandidate)
                ? $"\"{Path.GetFullPath(apkIcoCandidate)}\",0"
                : $"\"{fullExe}\",0";

            using var capKey = Registry.CurrentUser.CreateSubKey(CapabilitiesKey, writable: true);
            capKey.SetValue("ApplicationName", "Win-Android Runtime (WAR)");
            capKey.SetValue("ApplicationDescription", "Installs and launches Android APK, XAPK, APKS, and APKM files locally via a compatible runtime.");
            using var fa = capKey.CreateSubKey("FileAssociations", writable: true);

            foreach (var (ext, progId, desc) in SupportedAssociations)
            {
                var progKeyPath = $@"Software\Classes\{progId}";
                using (var progKey = Registry.CurrentUser.CreateSubKey(progKeyPath, writable: true))
                {
                    progKey.SetValue(null, desc);
                    progKey.SetValue("FriendlyTypeName", $"{desc} (WAR)");

                    using (var iconKey = progKey.CreateSubKey("DefaultIcon", writable: true))
                    {
                        iconKey.SetValue(null, defaultIconValue);
                    }

                    using (var cmdKey = progKey.CreateSubKey(@"shell\open\command", writable: true))
                    {
                        cmdKey.SetValue(null, $"\"{fullExe}\" \"%1\"");
                    }

                    using (var shellOpen = progKey.CreateSubKey(@"shell\open", writable: true))
                    {
                        shellOpen.SetValue("FriendlyAppName", "Win-Android Runtime (WAR)");
                    }
                }

                // Always register under OpenWithProgids so users can pick WAR without hijacking defaults.
                using (var extKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ext}", writable: true))
                {
                    using (var openWith = extKey.CreateSubKey("OpenWithProgids", writable: true))
                    {
                        openWith.SetValue(progId, Array.Empty<byte>(), RegistryValueKind.Binary);
                    }

                    // Set as HKCU default ONLY when explicit consent is given.
                    if (setAsDefaultWithConsent)
                    {
                        var existing = extKey.GetValue(null) as string;
                        if (!string.IsNullOrEmpty(existing) && !existing.Equals(progId, StringComparison.Ordinal))
                        {
                            extKey.SetValue("WAR.PreviousHandler", existing, RegistryValueKind.String);
                        }
                        extKey.SetValue(null, progId, RegistryValueKind.String);
                    }
                }

                fa.SetValue(ext, progId);
            }

            using (var regApps = Registry.CurrentUser.CreateSubKey(AppRegKey, writable: true))
            {
                regApps.SetValue("Win-Android Runtime (WAR)", CapabilitiesKey);
            }

            NotifyShellChanged();
            var extList = string.Join(", ", SupportedAssociations.Select(a => a.Extension));
            return OperationResult.Ok(
                setAsDefaultWithConsent
                    ? $"Associated {extList} files with WAR (HKCU default)."
                    : $"Registered WAR as an available handler for {extList} (existing defaults preserved).");
        }
        catch (Exception ex)
        {
            return OperationResult.Fail("ASSOC_REGISTER_FAILED", "Failed to register Android package file associations.", ex.Message);
        }
    }

    public static OperationResult RepairApkAssociation(string warExePath) =>
        RegisterApkAssociation(warExePath, setAsDefaultWithConsent: true);

    public static OperationResult UnregisterApkAssociation()
    {
        try
        {
            foreach (var (ext, progId, _) in SupportedAssociations)
            {
                using (var extKey = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{ext}", writable: true))
                {
                    if (extKey is not null)
                    {
                        using (var openWith = extKey.OpenSubKey("OpenWithProgids", writable: true))
                        {
                            openWith?.DeleteValue(progId, throwOnMissingValue: false);
                        }

                        var current = extKey.GetValue(null) as string;
                        if (string.Equals(current, progId, StringComparison.Ordinal))
                        {
                            var prev = extKey.GetValue("WAR.PreviousHandler") as string;
                            if (!string.IsNullOrEmpty(prev))
                            {
                                extKey.SetValue(null, prev, RegistryValueKind.String);
                            }
                            else
                            {
                                extKey.DeleteValue(string.Empty, throwOnMissingValue: false);
                            }
                        }
                        extKey.DeleteValue("WAR.PreviousHandler", throwOnMissingValue: false);
                    }
                }

                Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{progId}", throwOnMissingSubKey: false);
            }

            Registry.CurrentUser.DeleteSubKeyTree(@"Software\WAR", throwOnMissingSubKey: false);

            using (var regApps = Registry.CurrentUser.OpenSubKey(AppRegKey, writable: true))
            {
                regApps?.DeleteValue("Win-Android Runtime (WAR)", throwOnMissingValue: false);
            }

            NotifyShellChanged();
            return OperationResult.Ok("Removed WAR file associations (.apk, .xapk, .apks, .apkm) cleanly.");
        }
        catch (Exception ex)
        {
            return OperationResult.Fail("ASSOC_REMOVE_FAILED", "Failed to remove WAR file associations.", ex.Message);
        }
    }

    public static string? GetCurrentHandlerCommand()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"{ProgIdKey}\shell\open\command");
            return key?.GetValue(null) as string;
        }
        catch
        {
            return null;
        }
    }

    private static void NotifyShellChanged()
    {
        try
        {
            SHChangeNotify(ShcneAssocChanged, ShcnfIdList, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
        }
    }
}
