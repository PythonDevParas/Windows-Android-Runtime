using System.IO.Compression;
using WAR.Core.Models;

namespace WAR.Core;

/// <summary>
/// Validates and inspects untrusted Android APK files safely without executing them.
/// Combines native ZIP/SHA-256 preflight checks (WAR.Native.dll) with managed AXML
/// and resources.arsc metadata extraction.
/// </summary>
public sealed class APKHandler
{
    private const int MaxManifestBytes = 16 * 1024 * 1024;
    private const int MaxArscBytes = 64 * 1024 * 1024;

    private readonly Logger _logger;

    public APKHandler(Logger logger)
    {
        _logger = logger;
    }

    public ApkMetadata InspectApk(string rawApkPath, bool computeHash = true, Action<ulong, ulong>? onHashProgress = null)
    {
        var fallbackName = Path.GetFileName(rawApkPath ?? string.Empty);

        if (string.IsNullOrWhiteSpace(rawApkPath))
        {
            return Invalid(rawApkPath ?? string.Empty, fallbackName, "No APK file path was provided.");
        }

        var (pathErr, canonicalPath) = NativeBridge.ValidatePath(rawApkPath, requireExistingFile: true);
        if (pathErr != 0 || canonicalPath is null)
        {
            return Invalid(rawApkPath, fallbackName, "The APK file could not be found or its path is invalid.");
        }

        var ext = Path.GetExtension(canonicalPath);
        if (!ext.Equals(".apk", StringComparison.OrdinalIgnoreCase))
        {
            return Invalid(
                canonicalPath,
                Path.GetFileName(canonicalPath),
                ext.Equals(".xapk", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".apks", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".apkm", StringComparison.OrdinalIgnoreCase)
                    ? $"Split bundle format ({ext}) must be inspected via SplitBundleHandler (double-click directly in WAR.exe)."
                    : $"Unsupported file extension '{ext}'. Select an Android .apk, .xapk, .apks, or .apkm file.");
        }

        var fileName = Path.GetFileName(canonicalPath);
        var preflight = NativeBridge.RunApkPreflight(canonicalPath, computeHash, onHashProgress);
        if (preflight.ErrorCode != 0)
        {
            var reason = string.IsNullOrWhiteSpace(preflight.ErrorMessage)
                ? $"Invalid APK file (error {preflight.ErrorCode})."
                : preflight.ErrorMessage;
            if (preflight.ErrorCode == 1223 /* ERROR_CANCELLED */)
                _logger.Info("APKHandler", $"Preflight cancelled for '{fileName}'.");
            else
                _logger.Warn("APKHandler", $"Preflight rejected '{fileName}': {reason}");
            return Invalid(canonicalPath, fileName, reason, (long)preflight.FileSize);
        }

        try
        {
            using var fs = new FileStream(canonicalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

            var manifestEntry = archive.GetEntry("AndroidManifest.xml");
            if (manifestEntry is null)
            {
                return Invalid(canonicalPath, fileName, "Invalid APK: AndroidManifest.xml is missing.", (long)preflight.FileSize, preflight.Sha256);
            }

            var manifestBytes = ReadEntryBounded(manifestEntry, MaxManifestBytes);
            var manifest = AxmlParser.ParseManifest(manifestBytes);

            if (string.IsNullOrWhiteSpace(manifest.PackageName))
            {
                return Invalid(canonicalPath, fileName, "Invalid APK: Package name could not be read from AndroidManifest.xml.", (long)preflight.FileSize, preflight.Sha256);
            }

            // Collect ABIs and exact .so filenames strictly from lib/<abi>/*.so entries.
            var libsByAbi = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var entry in archive.Entries)
            {
                var full = entry.FullName.Replace('\\', '/');
                if (!full.StartsWith("lib/", StringComparison.Ordinal) || !full.EndsWith(".so", StringComparison.OrdinalIgnoreCase))
                    continue;
                var parts = full.Split('/');
                if (parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[1]))
                {
                    var abi = parts[1];
                    var libName = parts[^1];
                    if (!libsByAbi.TryGetValue(abi, out var list))
                    {
                        list = [];
                        libsByAbi[abi] = list;
                    }
                    if (!list.Contains(libName, StringComparer.Ordinal))
                        list.Add(libName);
                }
            }
            var sortedLibsByAbi = libsByAbi
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(
                    kv => kv.Key,
                    kv => (IReadOnlyList<string>)kv.Value.OrderBy(n => n, StringComparer.Ordinal).ToArray(),
                    StringComparer.Ordinal);
            var abis = sortedLibsByAbi.Keys.ToArray();

            // Resolve app label and icon resource path from resources.arsc when referenced by ID.
            string appName = manifest.AppLabelRaw ?? string.Empty;
            string? iconPath = manifest.AppIconRaw;

            var wantedResIds = new HashSet<uint>();
            if (string.IsNullOrEmpty(appName) && manifest.AppLabelResId.HasValue)
                wantedResIds.Add(manifest.AppLabelResId.Value);
            if (string.IsNullOrEmpty(iconPath) && manifest.AppIconResId.HasValue)
                wantedResIds.Add(manifest.AppIconResId.Value);

            if (wantedResIds.Count > 0)
            {
                var arscEntry = archive.GetEntry("resources.arsc");
                if (arscEntry is not null && arscEntry.Length > 0 && arscEntry.Length <= MaxArscBytes)
                {
                    try
                    {
                        var arscBytes = ReadEntryBounded(arscEntry, MaxArscBytes);
                        var arsc = AxmlParser.ParseResourcesArsc(arscBytes, wantedResIds);
                        if (string.IsNullOrEmpty(appName) && manifest.AppLabelResId.HasValue)
                            appName = arsc.GetString(manifest.AppLabelResId.Value) ?? string.Empty;

                        if (string.IsNullOrEmpty(iconPath) && manifest.AppIconResId.HasValue)
                        {
                            iconPath = SelectBestRasterIcon(archive, arscBytes, arsc, manifest.AppIconResId.Value);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn("APKHandler", $"Optional resources.arsc lookup skipped for '{fileName}': {ex.Message}");
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(appName))
            {
                appName = Path.GetFileNameWithoutExtension(fileName);
            }

            return new ApkMetadata(
                FilePath: canonicalPath,
                FileName: fileName,
                FileSizeBytes: (long)preflight.FileSize,
                Sha256Hex: preflight.Sha256,
                PackageName: manifest.PackageName,
                ApplicationName: appName,
                VersionName: string.IsNullOrWhiteSpace(manifest.VersionName) ? "unknown" : manifest.VersionName,
                VersionCode: manifest.VersionCode,
                MinSdkVersion: manifest.MinSdkVersion,
                TargetSdkVersion: manifest.TargetSdkVersion,
                LaunchActivity: manifest.LaunchActivity,
                IconEntryPath: iconPath,
                SupportedAbis: abis,
                RequestedPermissions: manifest.Permissions.ToArray(),
                IsDebuggable: manifest.IsDebuggable,
                HasClassesDex: preflight.HasDex,
                HasNativeLibs: preflight.HasNativeLibs,
                IsValid: true,
                ValidationError: null,
                IsSplitRequired: manifest.IsSplitRequired,
                SplitName: manifest.SplitName,
                RequiredSplitTypes: manifest.RequiredSplitTypes,
                NativeLibrariesByAbi: sortedLibsByAbi,
                RequiredGlEsVersion: manifest.RequiredGlEsVersion,
                RequiredFeatures: manifest.RequiredFeatures.ToArray(),
                UsesLibraries: manifest.UsesLibraries.ToArray(),
                MetaDataKeys: manifest.MetaDataKeys.ToArray());
        }
        catch (InvalidDataException ex)
        {
            _logger.Warn("APKHandler", $"Manifest parse failure for '{fileName}': {ex.Message}");
            return Invalid(canonicalPath, fileName, $"Invalid APK metadata: {ex.Message}", (long)preflight.FileSize, preflight.Sha256);
        }
        catch (Exception ex)
        {
            _logger.Error("APKHandler", $"Failed to inspect '{fileName}'", ex);
            return Invalid(canonicalPath, fileName, "The APK file appears corrupted or unreadable.", (long)preflight.FileSize, preflight.Sha256);
        }
    }

    private static string? SelectBestRasterIcon(
        ZipArchive archive,
        byte[] arscBytes,
        AxmlParser.ArscLookup initialLookup,
        uint rootIconId)
    {
        var pathsToCheck = new List<string>(initialLookup.GetAllStrings(rootIconId));
        var xmlPaths = pathsToCheck
            .Where(p => p.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .Take(4)
            .ToList();

        if (xmlPaths.Count > 0)
        {
            var refIds = new HashSet<uint>();
            foreach (var xmlPath in xmlPaths)
            {
                var entry = archive.GetEntry(xmlPath);
                if (entry is null || entry.Length <= 0 || entry.Length > 1024 * 1024) continue;
                var xmlBytes = ReadEntryBounded(entry, 1024 * 1024);
                foreach (var r in AxmlParser.ParseDrawableXmlReferences(xmlBytes))
                    refIds.Add(r);
            }
            if (refIds.Count > 0)
            {
                var extra = AxmlParser.ParseResourcesArsc(arscBytes, refIds);
                foreach (var rid in refIds)
                    pathsToCheck.AddRange(extra.GetAllStrings(rid));
            }
        }

        string? bestPath = null;
        int bestScore = -1;
        string? fallbackPath = null;

        foreach (var candidate in pathsToCheck.Distinct(StringComparer.Ordinal))
        {
            var entry = archive.GetEntry(candidate);
            if (entry is null || entry.Length <= 0) continue;
            fallbackPath ??= candidate;

            if (!candidate.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
            var (w, h) = ReadPngDimensions(entry);
            if (w <= 0 || h <= 0) continue;
            // Skip 1x1 stub drawables and pick largest near-square PNG (preferring 128-256 px for Windows ICO).
            if (w < 16 || h < 16) continue;
            var ratio = Math.Max(w, h) / (double)Math.Min(w, h);
            if (ratio > 1.4) continue;

            var score = (w <= 256 && h <= 256) ? (100000 + w * h) : (50000 - Math.Abs(w - 256));
            if (score > bestScore)
            {
                bestScore = score;
                bestPath = candidate;
            }
        }

        return bestPath ?? fallbackPath;
    }

    private static (int Width, int Height) ReadPngDimensions(ZipArchiveEntry entry)
    {
        try
        {
            using var s = entry.Open();
            Span<byte> hdr = stackalloc byte[24];
            int total = 0;
            while (total < 24)
            {
                var n = s.Read(hdr.Slice(total));
                if (n <= 0) return (0, 0);
                total += n;
            }
            // Verify PNG signature (89 50 4E 47 0D 0A 1A 0A) + big-endian IHDR width/height.
            if (hdr[0] != 0x89 || hdr[1] != 0x50 || hdr[2] != 0x4E || hdr[3] != 0x47)
                return (0, 0);
            int w = (hdr[16] << 24) | (hdr[17] << 16) | (hdr[18] << 8) | hdr[19];
            int h = (hdr[20] << 24) | (hdr[21] << 16) | (hdr[22] << 8) | hdr[23];
            return (w, h);
        }
        catch
        {
            return (0, 0);
        }
    }

    private static byte[] ReadEntryBounded(ZipArchiveEntry entry, int maxBytes)
    {
        if (entry.Length > maxBytes)
            throw new InvalidDataException($"Entry '{entry.FullName}' exceeds size limit.");
        using var stream = entry.Open();
        using var ms = new MemoryStream((int)Math.Min(entry.Length, 1024 * 1024));
        var buffer = new byte[16384];
        int total = 0;
        while (true)
        {
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"Entry '{entry.FullName}' exceeded decompressed size limit.");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static ApkMetadata Invalid(string path, string name, string error, long size = 0, string sha = "") =>
        new(
            FilePath: path,
            FileName: name,
            FileSizeBytes: size,
            Sha256Hex: sha,
            PackageName: string.Empty,
            ApplicationName: string.Empty,
            VersionName: string.Empty,
            VersionCode: 0,
            MinSdkVersion: null,
            TargetSdkVersion: null,
            LaunchActivity: null,
            IconEntryPath: null,
            SupportedAbis: [],
            RequestedPermissions: [],
            IsDebuggable: false,
            HasClassesDex: false,
            HasNativeLibs: false,
            IsValid: false,
            ValidationError: error);
}
