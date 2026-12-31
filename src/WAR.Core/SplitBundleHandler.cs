using System.IO.Compression;
using System.Text.RegularExpressions;
using WAR.Core.Models;

namespace WAR.Core;

public sealed record ObbAsset(string PackageName, string FileName, string ExtractedPath);

public sealed class PreparedInstallPackage : IDisposable
{
    public required ApkMetadata EffectiveApk { get; init; }
    public required IReadOnlyList<string> ApkPaths { get; init; }
    public required IReadOnlyList<string> IncludedSplits { get; init; }
    public required IReadOnlyList<string> SkippedSplits { get; init; }
    public required IReadOnlyList<ObbAsset> ObbFiles { get; init; }
    public string? SourcePath { get; init; }
    public string? TempDirectory { get; init; }
    public bool IsBundle { get; init; }
    public bool IsSplitInstall => ApkPaths.Count > 1;

    public void Dispose()
    {
        if (string.IsNullOrWhiteSpace(TempDirectory)) return;
        try
        {
            if (Directory.Exists(TempDirectory))
            {
                Directory.Delete(TempDirectory, recursive: true);
            }
        }
        catch
        {
            // Temp cleanup failure must never fail an otherwise successful install.
        }
    }
}

/// <summary>
/// Safely handles Android split APK sets (.xapk, .apks, .apkm) and auto-discovers
/// matching sibling split_config.*.apk files placed next to a split base APK.
/// Prevents incomplete installations (such as installing a bare base.apk with no
/// lib/arm64-v8a/*.so entries) that crash at launch with UnsatisfiedLinkError.
/// </summary>
public static class SplitBundleHandler
{
    private const int MaxBundleEntries = 2000;
    private const int MaxSiblingCandidates = 64;
    private const int MaxManifestBytes = 16 * 1024 * 1024;
    private const long MaxExtractedBytes = 16L * 1024L * 1024L * 1024L; // 16 GiB

    private static readonly Regex SafePackageRegex =
        new(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$", RegexOptions.Compiled);

    private static readonly string[] ForeignAbiSplitTokens =
    [
        "armeabi_v7a", "armeabi-v7a", "armeabi",
        "x86_64", "x86-64", "x86",
        "mips64", "mips"
    ];

    public static bool IsBundleExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path);
        return ext.Equals(".xapk", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".apks", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".apkm", StringComparison.OrdinalIgnoreCase);
    }

    public static (PreparedInstallPackage? Package, string? ErrorMessage) PrepareForInstall(
        string rawPath,
        APKHandler apkHandler,
        Logger logger,
        string preferredAbi = "arm64-v8a",
        Action<ulong, ulong>? onHashProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return (null, "No APK or bundle file path was provided.");

        if (IsBundleExtension(rawPath))
            return PrepareBundle(rawPath, apkHandler, logger, preferredAbi);

        var baseApk = apkHandler.InspectApk(rawPath, computeHash: true, onHashProgress: onHashProgress);
        cancellationToken.ThrowIfCancellationRequested();
        if (!baseApk.IsValid)
            return (null, baseApk.ValidationError ?? "Invalid APK file.");

        // Check for sibling split APKs if this looks like a split base without native libs
        // (or any split-required base APK).
        if ((baseApk.IsSplitRequired || baseApk.RequiresAbiSplit) && baseApk.SupportedAbis.Count == 0)
        {
            return DiscoverAndAssembleSiblingSplits(baseApk, apkHandler, logger, preferredAbi);
        }

        return (new PreparedInstallPackage
        {
            EffectiveApk = baseApk,
            ApkPaths = [baseApk.FilePath],
            IncludedSplits = [],
            SkippedSplits = [],
            ObbFiles = [],
            SourcePath = baseApk.FilePath,
            TempDirectory = null,
            IsBundle = false
        }, null);
    }

    public static (PreparedInstallPackage? Package, string? ErrorMessage) PrepareBundle(
        string rawBundlePath,
        APKHandler apkHandler,
        Logger logger,
        string preferredAbi = "arm64-v8a")
    {
        var (pathErr, canonicalPath) = NativeBridge.ValidatePath(rawBundlePath, requireExistingFile: true);
        if (pathErr != 0 || canonicalPath is null)
            return (null, "The bundle file could not be found or its path is invalid.");

        var tempDir = NativeBridge.CreateSecureTempDir("bundle");
        if (string.IsNullOrWhiteSpace(tempDir))
            return (null, "Could not create a secure temporary directory to extract the split bundle.");

        try
        {
            var extractedApks = new List<(string OriginalName, string Path)>();
            var extractedObbs = new List<ObbAsset>();
            long totalExtracted = 0;

            using (var fs = new FileStream(canonicalPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false))
            {
                if (archive.Entries.Count == 0)
                    throw new InvalidDataException("The bundle archive is empty.");
                if (archive.Entries.Count > MaxBundleEntries)
                    throw new InvalidDataException("The bundle archive exceeds the maximum allowed entry count.");

                int apkIndex = 0;
                int obbIndex = 0;
                foreach (var entry in archive.Entries)
                {
                    var normalized = entry.FullName.Replace('\\', '/');
                    if (normalized.EndsWith('/')) continue; // directory entry
                    if (IsUnsafeEntryName(normalized))
                        throw new InvalidDataException($"Bundle rejected: unsafe path entry '{normalized}'.");

                    if (normalized.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                    {
                        var safeBase = SanitizeFileName(Path.GetFileName(normalized));
                        if (string.IsNullOrWhiteSpace(safeBase)) safeBase = $"part_{apkIndex}.apk";
                        var destPath = Path.Combine(tempDir, $"{apkIndex:D3}_{safeBase}");
                        totalExtracted = ExtractEntryBounded(entry, destPath, totalExtracted);
                        extractedApks.Add((Path.GetFileName(normalized), destPath));
                        apkIndex++;
                    }
                    else if (TryParseObbEntry(normalized, out var obbPkg, out var obbFileName))
                    {
                        var obbDir = Path.Combine(tempDir, "obb", obbIndex.ToString("D3"));
                        Directory.CreateDirectory(obbDir);
                        var destPath = Path.Combine(obbDir, obbFileName);
                        totalExtracted = ExtractEntryBounded(entry, destPath, totalExtracted);
                        extractedObbs.Add(new ObbAsset(obbPkg, obbFileName, destPath));
                        obbIndex++;
                    }
                }
            }

            if (extractedApks.Count == 0)
                throw new InvalidDataException("No .apk files were found inside this bundle.");

            var inspected = new List<(string DisplayName, ApkMetadata Meta)>();
            foreach (var (origName, extractedPath) in extractedApks)
            {
                var meta = apkHandler.InspectApk(extractedPath);
                if (!meta.IsValid)
                {
                    logger.Warn("SplitBundle", $"Skipping invalid APK '{origName}' inside bundle: {meta.ValidationError}");
                    continue;
                }
                inspected.Add((origName, meta));
            }

            if (inspected.Count == 0)
                throw new InvalidDataException("No valid APK files were found inside this bundle.");

            var baseItem = inspected.FirstOrDefault(x => string.IsNullOrWhiteSpace(x.Meta.SplitName));
            if (baseItem.Meta is null)
                throw new InvalidDataException("The bundle does not contain a base APK (all APKs declare a split attribute).");

            var splits = inspected
                .Where(x => !ReferenceEquals(x.Meta, baseItem.Meta) &&
                            string.Equals(x.Meta.PackageName, baseItem.Meta.PackageName, StringComparison.Ordinal))
                .ToList();

            var assembled = AssemblePackage(
                baseItem.Meta,
                splits,
                extractedObbs,
                sourcePath: canonicalPath,
                tempDirectory: tempDir,
                isBundle: true,
                preferredAbi: preferredAbi,
                logger: logger);

            return (assembled, null);
        }
        catch (Exception ex)
        {
            logger.Error("SplitBundle", $"Failed to extract bundle '{Path.GetFileName(canonicalPath)}'", ex);
            try { Directory.Delete(tempDir, recursive: true); } catch { }
            return (null, $"Failed to read split bundle: {ex.Message}");
        }
    }

    private static (PreparedInstallPackage? Package, string? ErrorMessage) DiscoverAndAssembleSiblingSplits(
        ApkMetadata baseApk,
        APKHandler apkHandler,
        Logger logger,
        string preferredAbi)
    {
        var dir = Path.GetDirectoryName(baseApk.FilePath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return (BuildSingle(baseApk), null);
        }

        var baseFull = Path.GetFullPath(baseApk.FilePath);
        var baseStem = Path.GetFileNameWithoutExtension(baseApk.FilePath);

        // Prioritize likely split filenames so large unrelated APKs in Downloads are not scanned first.
        var candidates = Directory.GetFiles(dir, "*.apk", SearchOption.TopDirectoryOnly)
            .Where(p => !string.Equals(Path.GetFullPath(p), baseFull, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => ScoreSiblingName(Path.GetFileName(p), baseStem, baseApk.PackageName, preferredAbi))
            .Take(MaxSiblingCandidates)
            .ToList();

        var matchingSplits = new List<(string DisplayName, ApkMetadata Meta)>();
        foreach (var candidate in candidates)
        {
            if (!TryPeekSplitManifest(candidate, out var pkg, out var splitName)) continue;
            if (!string.Equals(pkg, baseApk.PackageName, StringComparison.Ordinal)) continue;
            if (string.IsNullOrWhiteSpace(splitName)) continue;

            var splitMeta = apkHandler.InspectApk(candidate);
            if (!splitMeta.IsValid)
            {
                logger.Warn("SplitBundle", $"Skipping invalid sibling split '{Path.GetFileName(candidate)}': {splitMeta.ValidationError}");
                continue;
            }
            matchingSplits.Add((Path.GetFileName(candidate), splitMeta));
        }

        if (matchingSplits.Count == 0)
        {
            return (BuildSingle(baseApk), null);
        }

        logger.Info("SplitBundle",
            $"Discovered {matchingSplits.Count} sibling split APK(s) for '{baseApk.PackageName}' in '{dir}'.");

        var assembled = AssemblePackage(
            baseApk,
            matchingSplits,
            obbFiles: [],
            sourcePath: baseApk.FilePath,
            tempDirectory: null,
            isBundle: false,
            preferredAbi: preferredAbi,
            logger: logger);

        return (assembled, null);
    }

    private static PreparedInstallPackage BuildSingle(ApkMetadata baseApk) => new()
    {
        EffectiveApk = baseApk,
        ApkPaths = [baseApk.FilePath],
        IncludedSplits = [],
        SkippedSplits = [],
        ObbFiles = [],
        SourcePath = baseApk.FilePath,
        TempDirectory = null,
        IsBundle = false
    };

    private static PreparedInstallPackage AssemblePackage(
        ApkMetadata baseApk,
        List<(string DisplayName, ApkMetadata Meta)> splitCandidates,
        IReadOnlyList<ObbAsset> obbFiles,
        string sourcePath,
        string? tempDirectory,
        bool isBundle,
        string preferredAbi,
        Logger logger)
    {
        var selectedPaths = new List<string> { baseApk.FilePath };
        var includedSplits = new List<string>();
        var skippedSplits = new List<string>();

        var mergedLibs = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        MergeLibs(mergedLibs, baseApk.NativeLibrariesByAbi);

        var skippedNativeAbis = new HashSet<string>(StringComparer.Ordinal);
        bool hasPreferredAbiSplit = false;

        foreach (var (displayName, meta) in splitCandidates)
        {
            if (meta.SupportedAbis.Count > 0)
            {
                if (meta.SupportedAbis.Contains(preferredAbi, StringComparer.OrdinalIgnoreCase))
                {
                    hasPreferredAbiSplit = true;
                    selectedPaths.Add(meta.FilePath);
                    includedSplits.Add(displayName);
                    MergeLibs(mergedLibs, meta.NativeLibrariesByAbi);
                }
                else
                {
                    foreach (var abi in meta.SupportedAbis) skippedNativeAbis.Add(abi);
                    skippedSplits.Add($"{displayName} (unsupported ABI: {string.Join(", ", meta.SupportedAbis)})");
                }
            }
            else if (LooksLikeForeignAbiSplit(meta.SplitName, displayName, preferredAbi))
            {
                skippedSplits.Add($"{displayName} (foreign ABI config split: {meta.SplitName ?? displayName})");
            }
            else
            {
                selectedPaths.Add(meta.FilePath);
                includedSplits.Add(displayName);
                MergeLibs(mergedLibs, meta.NativeLibrariesByAbi);
            }
        }

        // If no compatible native ABI was found anywhere, surface the skipped ABIs so compatibility
        // checks report the exact unsupported ABI(s) instead of claiming no native libs existed.
        if (!hasPreferredAbiSplit && mergedLibs.Count == 0 && skippedNativeAbis.Count > 0)
        {
            foreach (var abi in skippedNativeAbis)
            {
                mergedLibs[abi] = [];
            }
        }

        var sortedLibs = mergedLibs
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(
                kv => kv.Key,
                kv => (IReadOnlyList<string>)kv.Value.OrderBy(n => n, StringComparer.Ordinal).ToArray(),
                StringComparer.Ordinal);
        var effectiveAbis = sortedLibs.Keys.ToArray();

        var effectiveApk = baseApk with
        {
            FileSizeBytes = selectedPaths.Sum(p => new FileInfo(p).Length),
            SupportedAbis = effectiveAbis,
            HasNativeLibs = baseApk.HasNativeLibs || effectiveAbis.Length > 0,
            NativeLibrariesByAbi = sortedLibs
        };

        logger.Info("SplitBundle",
            $"Prepared '{baseApk.PackageName}': {selectedPaths.Count} APK(s) selected ({includedSplits.Count} split(s) included, {skippedSplits.Count} skipped, {obbFiles.Count} OBB(s)).");
        foreach (var s in skippedSplits)
        {
            logger.Info("SplitBundle", $"Skipped split: {s}");
        }

        return new PreparedInstallPackage
        {
            EffectiveApk = effectiveApk,
            ApkPaths = selectedPaths,
            IncludedSplits = includedSplits,
            SkippedSplits = skippedSplits,
            ObbFiles = obbFiles,
            SourcePath = sourcePath,
            TempDirectory = tempDirectory,
            IsBundle = isBundle
        };
    }

    public static int CopyObbFilesIfAny(PreparedInstallPackage pkg, string? runtimeDataDir, Logger logger)
    {
        if (pkg.ObbFiles.Count == 0 || string.IsNullOrWhiteSpace(runtimeDataDir)) return 0;

        int copied = 0;
        foreach (var obb in pkg.ObbFiles)
        {
            if (!SafePackageRegex.IsMatch(obb.PackageName)) continue;
            var safeName = SanitizeFileName(obb.FileName);
            if (string.IsNullOrWhiteSpace(safeName) || !safeName.EndsWith(".obb", StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                // Verified Tinydroid emulated storage root: <dataDir>\storage\emulated\0\Android\obb\<pkg>\
                var destDir = Path.Combine(runtimeDataDir, "storage", "emulated", "0", "Android", "obb", obb.PackageName);
                Directory.CreateDirectory(destDir);
                var destPath = Path.Combine(destDir, safeName);
                File.Copy(obb.ExtractedPath, destPath, overwrite: true);
                copied++;
                logger.Info("SplitBundle", $"Copied OBB asset to '{destPath}'.");
            }
            catch (Exception ex)
            {
                logger.Warn("SplitBundle", $"Failed to copy OBB '{obb.FileName}': {ex.Message}");
            }
        }
        return copied;
    }

    public static void LogSelectedAbiDetails(Logger logger, ApkMetadata apk, string preferredAbi = "arm64-v8a")
    {
        var allAbis = apk.SupportedAbis.Count > 0 ? string.Join(", ", apk.SupportedAbis) : "none";
        var selectedAbi = apk.SupportedAbis.Contains(preferredAbi, StringComparer.OrdinalIgnoreCase)
            ? preferredAbi
            : (apk.SupportedAbis.Count == 0
                ? (apk.RequiresAbiSplit ? "MISSING (requires ABI split)" : "none (pure DEX / no lib/*.so)")
                : "incompatible");

        logger.Info("NativeLibs",
            $"Package '{apk.PackageName}': available_abis=[{allAbis}], selected_abi='{selectedAbi}', is_split_required={apk.IsSplitRequired}, required_split_types='{apk.RequiredSplitTypes ?? ""}'.");

        if (apk.NativeLibrariesByAbi is null || apk.NativeLibrariesByAbi.Count == 0)
            return;

        if (apk.NativeLibrariesByAbi.TryGetValue(preferredAbi, out var selectedLibs) && selectedLibs.Count > 0)
        {
            const int maxLogged = 60;
            var shown = selectedLibs.Take(maxLogged).ToArray();
            var suffix = selectedLibs.Count > maxLogged ? $" ... (+{selectedLibs.Count - maxLogged} more)" : string.Empty;
            logger.Info("NativeLibs",
                $"Native libraries for '{preferredAbi}' ({selectedLibs.Count}): {string.Join(", ", shown)}{suffix}");
        }
        else
        {
            foreach (var kv in apk.NativeLibrariesByAbi)
            {
                logger.Info("NativeLibs",
                    $"Native libraries for '{kv.Key}' ({kv.Value.Count}): {string.Join(", ", kv.Value.Take(30))}");
            }
        }
    }

    private static bool TryPeekSplitManifest(string apkPath, out string packageName, out string? splitName)
    {
        packageName = string.Empty;
        splitName = null;
        try
        {
            using var fs = new FileStream(apkPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
            var entry = archive.GetEntry("AndroidManifest.xml");
            if (entry is null || entry.Length <= 0 || entry.Length > MaxManifestBytes) return false;
            using var s = entry.Open();
            using var ms = new MemoryStream((int)Math.Min(entry.Length, 256 * 1024));
            var buf = new byte[8192];
            int total = 0;
            int read;
            while ((read = s.Read(buf, 0, buf.Length)) > 0)
            {
                total += read;
                if (total > MaxManifestBytes) return false;
                ms.Write(buf, 0, read);
            }
            var manifest = AxmlParser.ParseManifest(ms.ToArray());
            if (string.IsNullOrWhiteSpace(manifest.PackageName)) return false;
            packageName = manifest.PackageName;
            splitName = manifest.SplitName;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int ScoreSiblingName(string fileName, string baseStem, string packageName, string preferredAbi)
    {
        int score = 0;
        if (fileName.Contains(preferredAbi, StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains("arm64", StringComparison.OrdinalIgnoreCase)) score += 40;
        if (fileName.Contains("split", StringComparison.OrdinalIgnoreCase)) score += 20;
        if (fileName.Contains("config", StringComparison.OrdinalIgnoreCase)) score += 15;
        if (fileName.StartsWith(baseStem, StringComparison.OrdinalIgnoreCase)) score += 10;
        if (fileName.Contains(packageName, StringComparison.OrdinalIgnoreCase)) score += 10;
        return score;
    }

    private static bool LooksLikeForeignAbiSplit(string? splitName, string fileName, string preferredAbi)
    {
        var probe = $"{splitName} {fileName}".ToLowerInvariant();
        if (probe.Contains(preferredAbi.ToLowerInvariant(), StringComparison.Ordinal) ||
            probe.Contains("arm64", StringComparison.Ordinal))
        {
            return false;
        }
        return ForeignAbiSplitTokens.Any(tok => probe.Contains(tok, StringComparison.Ordinal));
    }

    private static void MergeLibs(
        Dictionary<string, List<string>> target,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? source)
    {
        if (source is null) return;
        foreach (var (abi, libs) in source)
        {
            if (!target.TryGetValue(abi, out var list))
            {
                list = [];
                target[abi] = list;
            }
            foreach (var lib in libs)
            {
                if (!list.Contains(lib, StringComparer.Ordinal))
                    list.Add(lib);
            }
        }
    }

    private static bool TryParseObbEntry(string normalizedEntry, out string packageName, out string fileName)
    {
        packageName = string.Empty;
        fileName = string.Empty;
        if (!normalizedEntry.EndsWith(".obb", StringComparison.OrdinalIgnoreCase)) return false;

        // Expected XAPK layout: Android/obb/<package>/<filename>.obb
        var idx = normalizedEntry.IndexOf("Android/obb/", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return false;
        var rest = normalizedEntry[(idx + "Android/obb/".Length)..];
        var parts = rest.Split('/');
        if (parts.Length != 2) return false;
        if (!SafePackageRegex.IsMatch(parts[0]) || string.IsNullOrWhiteSpace(parts[1])) return false;

        packageName = parts[0];
        fileName = SanitizeFileName(parts[1]);
        return !string.IsNullOrWhiteSpace(fileName);
    }

    private static bool IsUnsafeEntryName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        if (name.StartsWith('/') || name.StartsWith('\\')) return true;
        if (name.Contains('\0')) return true;
        if (name.Length >= 2 && name[1] == ':') return true;
        return name.Split(['/', '\\']).Any(seg => seg == "..");
    }

    private static long ExtractEntryBounded(ZipArchiveEntry entry, string destPath, long totalSoFar)
    {
        if (totalSoFar + entry.Length > MaxExtractedBytes)
            throw new InvalidDataException("Bundle exceeds maximum allowed extracted size.");

        using var src = entry.Open();
        using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
        var buf = new byte[64 * 1024];
        long total = totalSoFar;
        int read;
        while ((read = src.Read(buf, 0, buf.Length)) > 0)
        {
            total += read;
            if (total > MaxExtractedBytes)
                throw new InvalidDataException("Bundle exceeded decompressed safety limit.");
            dst.Write(buf, 0, read);
        }
        return total;
    }

    private static string SanitizeFileName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return cleaned.Length > 120 ? cleaned[..120] : cleaned;
    }
}
