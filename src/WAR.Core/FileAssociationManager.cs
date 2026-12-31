using System.Runtime.InteropServices;
using Microsoft.Win32;
using WAR.Core.Models;

namespace WAR.Core;

/// <summary>
/// Per-user Windows Registry APK file association (HKCU\Software\Classes).
/// Requires NO administrator privileges, quotes "%1" safely for paths with spaces,
/// never associates .apk directly with Python, and supports repair & clean uninstall.
/// </summary>
public static class FileAssociationManager
{
    public const string ExtensionKey = @"Software\Classes\.apk";
    public const string ProgId = "WAR.APK";
    public const string ProgIdKey = @"Software\Classes\WAR.APK";
    public const string AppRegKey = @"Software\RegisteredApplications";
    public const string CapabilitiesKey = @"Software\WAR\Capabilities";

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
            return OperationResult.Fail("INVALID_HANDLER", "APK files must be associated with WAR.exe, never Python directly.");
        }

        try
        {
            // Register WAR.APK ProgId with properly quoted command line supporting spaces.
            using (var progKey = Registry.CurrentUser.CreateSubKey(ProgIdKey, writable: true))
            {
                progKey.SetValue(null, "Android Application Package");
                progKey.SetValue("FriendlyTypeName", "Android Application Package (WAR)");

                using (var iconKey = progKey.CreateSubKey("DefaultIcon", writable: true))
                {
                    iconKey.SetValue(null, $"\"{fullExe}\",0");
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
            using (var extKey = Registry.CurrentUser.CreateSubKey(ExtensionKey, writable: true))
            {
                using (var openWith = extKey.CreateSubKey("OpenWithProgids", writable: true))
                {
                    openWith.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.Binary);
                }

                // Set as HKCU default ONLY when explicit consent is given.
                if (setAsDefaultWithConsent)
                {
                    var existing = extKey.GetValue(null) as string;
                    if (!string.IsNullOrEmpty(existing) && !existing.Equals(ProgId, StringComparison.Ordinal))
                    {
                        extKey.SetValue("WAR.PreviousHandler", existing, RegistryValueKind.String);
                    }
                    extKey.SetValue(null, ProgId, RegistryValueKind.String);
                }
            }

            // Register Windows Default Apps capabilities metadata.
            using (var capKey = Registry.CurrentUser.CreateSubKey(CapabilitiesKey, writable: true))
            {
                capKey.SetValue("ApplicationName", "Win-Android Runtime (WAR)");
                capKey.SetValue("ApplicationDescription", "Installs and launches Android APK files locally via a compatible runtime.");
                using var fa = capKey.CreateSubKey("FileAssociations", writable: true);
                fa.SetValue(".apk", ProgId);
            }

            using (var regApps = Registry.CurrentUser.CreateSubKey(AppRegKey, writable: true))
            {
                regApps.SetValue("Win-Android Runtime (WAR)", CapabilitiesKey);
            }

            NotifyShellChanged();
            return OperationResult.Ok(
                setAsDefaultWithConsent
                    ? "Associated .apk files with WAR (HKCU default)."
                    : "Registered WAR as an available .apk handler (existing default preserved).");
        }
        catch (Exception ex)
        {
            return OperationResult.Fail("ASSOC_REGISTER_FAILED", "Failed to register .apk file association.", ex.Message);
        }
    }

    public static OperationResult RepairApkAssociation(string warExePath) =>
        RegisterApkAssociation(warExePath, setAsDefaultWithConsent: true);

    public static OperationResult UnregisterApkAssociation()
    {
        try
        {
            using (var extKey = Registry.CurrentUser.OpenSubKey(ExtensionKey, writable: true))
            {
                if (extKey is not null)
                {
                    using (var openWith = extKey.OpenSubKey("OpenWithProgids", writable: true))
                    {
                        openWith?.DeleteValue(ProgId, throwOnMissingValue: false);
                    }

                    var current = extKey.GetValue(null) as string;
                    if (string.Equals(current, ProgId, StringComparison.Ordinal))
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

            Registry.CurrentUser.DeleteSubKeyTree(ProgIdKey, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\WAR", throwOnMissingSubKey: false);

            using (var regApps = Registry.CurrentUser.OpenSubKey(AppRegKey, writable: true))
            {
                regApps?.DeleteValue("Win-Android Runtime (WAR)", throwOnMissingValue: false);
            }

            NotifyShellChanged();
            return OperationResult.Ok("Removed WAR .apk file association cleanly.");
        }
        catch (Exception ex)
        {
            return OperationResult.Fail("ASSOC_REMOVE_FAILED", "Failed to remove .apk file association.", ex.Message);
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
