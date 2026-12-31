using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WAR.Core;

public sealed class WarReleaseEntry
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("tag")]
    public string Tag { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("released_at")]
    public string ReleasedAt { get; set; } = string.Empty;

    [JsonPropertyName("zip_url")]
    public string ZipUrl { get; set; } = string.Empty;

    [JsonPropertyName("zip_sha256")]
    public string ZipSha256 { get; set; } = string.Empty;

    [JsonPropertyName("installer_url")]
    public string InstallerUrl { get; set; } = string.Empty;

    [JsonPropertyName("notes")]
    public string Notes { get; set; } = string.Empty;
}

public sealed class WarUpdateManifest
{
    [JsonPropertyName("project")]
    public string Project { get; set; } = "Win-Android Runtime (WAR)";

    [JsonPropertyName("latest")]
    public string Latest { get; set; } = string.Empty;

    [JsonPropertyName("releases")]
    public List<WarReleaseEntry> Releases { get; set; } = [];
}

public sealed record UpdateCheckResult(
    bool Success,
    string CurrentVersion,
    string? LatestVersion,
    IReadOnlyList<WarReleaseEntry> NewerReleases,
    string? ErrorMessage);

/// <summary>
/// Lightweight on-demand updater for WAR.
/// Checks the official GitHub Pages endpoint (index.html), parses its embedded
/// JSON update manifest, lists newer semantic versions, and generates
/// %USERPROFILE%\.war.update\update.bat to download the verified update ZIP and
/// apply it WITHOUT removing installed Android apps or user data.
/// </summary>
public static class UpdateManager
{
    public const string DefaultEndpointUrl =
        "https://pythondevparas.github.io/Windows-Android-Runtime/index.html";

    private static readonly string[] AllowedDownloadHosts =
    [
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "codeload.github.com"
    ];

    private static readonly Regex ManifestScriptRegex = new(
        @"<script[^>]*id\s*=\s*[""']war-updates[""'][^>]*>(.*?)</script>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex Sha256Regex = new(
        @"^[0-9a-fA-F]{64}$",
        RegexOptions.Compiled);

    public static string GetUpdateWorkDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".war.update");

    public static string GetUpdateScriptPath() =>
        Path.Combine(GetUpdateWorkDir(), "update.bat");

    public static bool IsTrustedHttpsEndpoint(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTrustedReleaseZipUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        return AllowedDownloadHosts.Any(h => string.Equals(uri.Host, h, StringComparison.OrdinalIgnoreCase));
    }

    public static WarUpdateManifest? ParseManifestFromHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var m = ManifestScriptRegex.Match(html);
        if (!m.Success) return null;
        var json = m.Groups[1].Value.Trim();
        return JsonSerializer.Deserialize<WarUpdateManifest>(json);
    }

    public static bool IsNewerVersion(string candidate, string current)
    {
        if (!TryParseSemVer(candidate, out var cVer)) return false;
        if (!TryParseSemVer(current, out var curVer)) return false;
        return cVer > curVer;
    }

    public static bool TryParseSemVer(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var cleaned = raw.Trim().TrimStart('v', 'V');
        var dash = cleaned.IndexOf('-');
        if (dash > 0) cleaned = cleaned[..dash];
        var parts = cleaned.Split('.');
        if (parts.Length == 2) cleaned += ".0";
        return Version.TryParse(cleaned, out var parsed) && parsed is not null && SetOut(parsed, out version);

        static bool SetOut(Version v, out Version target)
        {
            target = v;
            return true;
        }
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(
        string? endpointUrl = null,
        string? currentVersion = null,
        CancellationToken cancellationToken = default)
    {
        var current = currentVersion ?? DiagnosticsEngine.WarVersion;
        var url = string.IsNullOrWhiteSpace(endpointUrl) ? DefaultEndpointUrl : endpointUrl.Trim();
        if (!IsTrustedHttpsEndpoint(url))
        {
            return new UpdateCheckResult(false, current, null, [], "Update endpoint must use HTTPS.");
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"WAR-Updater/{current}");
            var html = await http.GetStringAsync(url, cancellationToken);
            var manifest = ParseManifestFromHtml(html);
            if (manifest is null)
            {
                return new UpdateCheckResult(false, current, null, [],
                    "Update endpoint responded, but no valid 'war-updates' JSON manifest was found in index.html.");
            }

            var newer = manifest.Releases
                .Where(r => !string.IsNullOrWhiteSpace(r.Version) &&
                            IsNewerVersion(r.Version, current) &&
                            IsTrustedReleaseZipUrl(r.ZipUrl))
                .OrderByDescending(r => TryParseSemVer(r.Version, out var v) ? v : new Version(0, 0, 0))
                .ToArray();

            return new UpdateCheckResult(true, current, manifest.Latest, newer, null);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, current, null, [],
                $"Could not check for updates at '{url}': {ex.Message}");
        }
    }

    /// <summary>
    /// Writes %USERPROFILE%\.war.update\update.bat which downloads the verified
    /// update ZIP, verifies SHA-256 (when provided), extracts to staging, waits
    /// for WAR.exe to exit, and copies updated WAR files via robocopy /E /XD storage
    /// so installed Android apps, app data, OBBs, and user configs are NEVER deleted.
    /// </summary>
    public static string GenerateUpdateBatchFile(
        WarReleaseEntry release,
        string targetInstallDir,
        string? customWorkDir = null)
    {
        if (!IsTrustedReleaseZipUrl(release.ZipUrl))
            throw new InvalidOperationException("Refusing to generate update script for untrusted download URL.");
        if (release.ZipUrl.Contains('"') || release.ZipUrl.Contains('\r') || release.ZipUrl.Contains('\n'))
            throw new InvalidOperationException("Invalid characters in release URL.");
        if (!string.IsNullOrWhiteSpace(release.ZipSha256) && !Sha256Regex.IsMatch(release.ZipSha256.Trim()))
            throw new InvalidOperationException("Invalid SHA-256 format in update manifest.");

        var workDir = Path.GetFullPath(customWorkDir ?? GetUpdateWorkDir());
        Directory.CreateDirectory(workDir);
        var installDir = Path.GetFullPath(targetInstallDir).TrimEnd('\\');
        var batPath = Path.Combine(workDir, "update.bat");
        var safeVer = Regex.Replace(release.Version.Trim(), @"[^0-9A-Za-z._-]", "");
        var expectedSha = release.ZipSha256.Trim().ToUpperInvariant();

        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("setlocal EnableExtensions");
        sb.AppendLine("title WAR Updater");
        sb.AppendLine($"set \"WORK_DIR={workDir}\"");
        sb.AppendLine($"set \"INSTALL_DIR={installDir}\"");
        sb.AppendLine($"set \"ZIP_URL={release.ZipUrl}\"");
        sb.AppendLine($"set \"TARGET_VER={safeVer}\"");
        sb.AppendLine($"set \"EXPECTED_SHA={expectedSha}\"");
        sb.AppendLine("set \"ZIP_PATH=%WORK_DIR%\\war-update-%TARGET_VER%.zip\"");
        sb.AppendLine("set \"STAGE_DIR=%WORK_DIR%\\staging\"");
        sb.AppendLine("set \"LOG_FILE=%WORK_DIR%\\update.log\"");
        sb.AppendLine();
        sb.AppendLine("if not exist \"%WORK_DIR%\" mkdir \"%WORK_DIR%\"");
        sb.AppendLine("echo ==========================================================");
        sb.AppendLine("echo   WAR Updater - Installing WAR v%TARGET_VER%");
        sb.AppendLine("echo   Target: %INSTALL_DIR%");
        sb.AppendLine("echo   NOTE: Installed Android apps (Android.engine\\storage)");
        sb.AppendLine("echo         and user data (%%LOCALAPPDATA%%\\WAR) are PRESERVED.");
        sb.AppendLine("echo ==========================================================");
        sb.AppendLine("echo [%DATE% %TIME%] Starting WAR update to v%TARGET_VER% > \"%LOG_FILE%\"");
        sb.AppendLine();
        sb.AppendLine("echo Waiting for WAR.exe to exit...");
        sb.AppendLine("timeout /t 2 /nobreak >nul");
        sb.AppendLine(":wait_war");
        sb.AppendLine("tasklist /FI \"IMAGENAME eq WAR.exe\" 2>NUL | find /I \"WAR.exe\" >NUL");
        sb.AppendLine("if not errorlevel 1 (");
        sb.AppendLine("    timeout /t 1 /nobreak >nul");
        sb.AppendLine("    goto wait_war");
        sb.AppendLine(")");
        sb.AppendLine();
        sb.AppendLine("echo Downloading update package...");
        sb.AppendLine("curl.exe -fL --retry 3 -o \"%ZIP_PATH%\" \"%ZIP_URL%\"");
        sb.AppendLine("if errorlevel 1 (");
        sb.AppendLine("    echo ERROR: Failed to download update ZIP.>> \"%LOG_FILE%\"");
        sb.AppendLine("    echo ERROR: Failed to download update ZIP.");
        sb.AppendLine("    pause");
        sb.AppendLine("    exit /b 1");
        sb.AppendLine(")");
        sb.AppendLine();
        sb.AppendLine("if not \"%EXPECTED_SHA%\"==\"\" (");
        sb.AppendLine("    echo Verifying SHA-256 checksum...");
        sb.AppendLine("    powershell -NoProfile -Command \"$h=(Get-FileHash -LiteralPath '%ZIP_PATH%' -Algorithm SHA256).Hash; if($h -ne '%EXPECTED_SHA%'){ Write-Host 'SHA-256 MISMATCH:' $h; exit 1 }\"");
        sb.AppendLine("    if errorlevel 1 (");
        sb.AppendLine("        echo ERROR: SHA-256 verification failed! Update aborted.>> \"%LOG_FILE%\"");
        sb.AppendLine("        echo ERROR: SHA-256 verification failed! Existing WAR installation was NOT modified.");
        sb.AppendLine("        del /F /Q \"%ZIP_PATH%\" >nul 2>&1");
        sb.AppendLine("        pause");
        sb.AppendLine("        exit /b 1");
        sb.AppendLine("    )");
        sb.AppendLine(")");
        sb.AppendLine();
        sb.AppendLine("echo Extracting update package...");
        sb.AppendLine("if exist \"%STAGE_DIR%\" rmdir /S /Q \"%STAGE_DIR%\"");
        sb.AppendLine("powershell -NoProfile -Command \"Expand-Archive -LiteralPath '%ZIP_PATH%' -DestinationPath '%STAGE_DIR%' -Force\"");
        sb.AppendLine("if errorlevel 1 (");
        sb.AppendLine("    echo ERROR: Failed to extract update ZIP.>> \"%LOG_FILE%\"");
        sb.AppendLine("    echo ERROR: Failed to extract update ZIP.");
        sb.AppendLine("    pause");
        sb.AppendLine("    exit /b 1");
        sb.AppendLine(")");
        sb.AppendLine();
        sb.AppendLine("set \"SRC_DIR=%STAGE_DIR%\"");
        sb.AppendLine("if not exist \"%SRC_DIR%\\WAR.exe\" (");
        sb.AppendLine("    for /D %%D in (\"%STAGE_DIR%\\*\") do (");
        sb.AppendLine("        if exist \"%%D\\WAR.exe\" set \"SRC_DIR=%%D\"");
        sb.AppendLine("    )");
        sb.AppendLine(")");
        sb.AppendLine("if not exist \"%SRC_DIR%\\WAR.exe\" (");
        sb.AppendLine("    echo ERROR: Extracted archive does not contain WAR.exe.>> \"%LOG_FILE%\"");
        sb.AppendLine("    echo ERROR: Extracted archive does not contain WAR.exe. Aborting.");
        sb.AppendLine("    pause");
        sb.AppendLine("    exit /b 1");
        sb.AppendLine(")");
        sb.AppendLine();
        sb.AppendLine("echo Applying update (preserving Android.engine\\storage and user data)...");
        sb.AppendLine("robocopy \"%SRC_DIR%\" \"%INSTALL_DIR%\" /E /R:3 /W:1 /NP /NFL /NDL /XD \"storage\" \"runtime\" \"logs\" /XF \"config.json\" \"acl_device.json\" \"registry.db\" >> \"%LOG_FILE%\"");
        sb.AppendLine("if %ERRORLEVEL% GEQ 8 (");
        sb.AppendLine("    echo ERROR: File copy failed with robocopy exit code %ERRORLEVEL%.>> \"%LOG_FILE%\"");
        sb.AppendLine("    echo ERROR: Update copy failed. Check %LOG_FILE%");
        sb.AppendLine("    pause");
        sb.AppendLine("    exit /b 1");
        sb.AppendLine(")");
        sb.AppendLine();
        sb.AppendLine("echo Cleaning up temporary update files...");
        sb.AppendLine("if exist \"%STAGE_DIR%\" rmdir /S /Q \"%STAGE_DIR%\"");
        sb.AppendLine("if exist \"%ZIP_PATH%\" del /F /Q \"%ZIP_PATH%\" >nul 2>&1");
        sb.AppendLine("echo [%DATE% %TIME%] Update to v%TARGET_VER% completed successfully.>> \"%LOG_FILE%\"");
        sb.AppendLine("echo.");
        sb.AppendLine("echo WAR updated to v%TARGET_VER% successfully!");
        sb.AppendLine("echo All installed Android apps and user data were preserved.");
        sb.AppendLine("echo.");
        sb.AppendLine("pause");
        sb.AppendLine("exit /b 0");

        File.WriteAllText(batPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return batPath;
    }

    public static bool LaunchUpdateBatch(string batPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"\"{batPath}\"\"",
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(batPath) ?? GetUpdateWorkDir()
            };
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
