using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using WAR.Core.Models;

namespace WAR.Core;

public enum SplitPartKind
{
    Base,
    Architecture,
    Language,
    Density,
    FeatureOrAsset
}

public sealed record SplitPartInfo(
    string FileName,
    string? SplitName,
    SplitPartKind Kind,
    string? Qualifier,
    bool Included,
    string? Reason = null);

public sealed record ObbAsset(string PackageName, string FileName, string ExtractedPath);

public sealed class PreparedInstallPackage : IDisposable
{
    public required ApkMetadata EffectiveApk { get; init; }
    public required IReadOnlyList<string> ApkPaths { get; init; }
    public required IReadOnlyList<string> IncludedSplits { get; init; }
    public required IReadOnlyList<string> SkippedSplits { get; init; }
    public required IReadOnlyList<ObbAsset> ObbFiles { get; init; }
    public IReadOnlyList<SplitPartInfo> SplitParts { get; init; } = [];
    public IReadOnlyList<string> MissingRequiredSplits { get; init; } = [];
    public string? ManifestPackageName { get; init; }
    public string? SourcePath { get; init; }
    public string? TempDirectory { get; init; }
    public bool IsBundle { get; init; }
    public bool IsSplitInstall => ApkPaths.Count > 1;
    public bool IsStandaloneApk => !IsBundle && !IsSplitInstall && EffectiveApk.IsStandaloneApk;
    public bool IsIncomplete => MissingRequiredSplits.Count > 0;

    public string FormatSplitSummary()
    {
        if (SplitParts.Count == 0) return IsStandaloneApk ? "standalone APK" : "base APK";
        var included = SplitParts.Where(p => p.Included).ToList();
        var tokens = new List<string> { "base" };
        foreach (var p in included.Where(p => p.Kind == SplitPartKind.Architecture))
            tokens.Add(string.IsNullOrWhiteSpace(p.Qualifier) ? "abi" : p.Qualifier);
        int densityCount = included.Count(p => p.Kind == SplitPartKind.Density);
        if (densityCount > 0) tokens.Add(densityCount == 1 ? "density" : $"{densityCount} density");
        int langCount = included.Count(p => p.Kind == SplitPartKind.Language);
        if (langCount > 0) tokens.Add(langCount == 1 ? "language" : $"{langCount} lang");
        int featCount = included.Count(p => p.Kind == SplitPartKind.FeatureOrAsset);
        if (featCount > 0) tokens.Add(featCount == 1 ? "feature" : $"{featCount} features");
        return string.Join(" + ", tokens);
    }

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
/// Classifies base, architecture, language, density, and feature splits, prevents
/// incomplete installations, reports real extraction progress, and cleans up temp dirs.
/// </summary>
public static class SplitBundleHandler
{
    private const int MaxBundleEntries = 2000;
    private const int MaxSiblingCandidates = 64;
    private const int MaxManifestBytes = 16 * 1024 * 1024;
    private const int MaxBundleManifestJsonBytes = 1 * 1024 * 1024;
    private const long MaxExtractedBytes = 16L * 1024L * 1024L * 1024L; // 16 GiB

    private static readonly Regex SafePackageRegex =
        new(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$", RegexOptions.Compiled);

    private static readonly Regex LanguageQualifierRegex =
        new(@"^(?:[a-z]{2,3}(?:_[a-zA-Z0-9]{2,4})?|b\+[a-z]{2,3}(?:\+[a-zA-Z0-9]+)*)$", RegexOptions.Compiled);

    private static readonly HashSet<string> DensityQualifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "ldpi", "mdpi", "hdpi", "xhdpi", "xxhdpi", "xxxhdpi", "tvdpi", "anydpi", "nodpi"
    };

    private static readonly HashSet<string> NonLanguageTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "abi", "apk", "obb", "dex", "res", "arm", "x86", "dpi", "all", "raw", "lib", "app", "src", "bin", "base", "set"
    };

    private static readonly (string Token, string CanonicalAbi)[] AbiTokenMap =
    [
        ("arm64_v8a", "arm64-v8a"),
        ("arm64-v8a", "arm64-v8a"),
        ("armeabi_v7a", "armeabi-v7a"),
        ("armeabi-v7a", "armeabi-v7a"),
        ("armeabi", "armeabi"),
        ("x86_64", "x86_64"),
        ("x86-64", "x86_64"),
        ("x86", "x86"),
        ("mips64", "mips64"),
        ("mips", "mips")
    ];

    private sealed record XapkManifestMetadata(string? PackageName, IReadOnlyList<string> DeclaredSplitFiles);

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
        Action<ulong, ulong, string>? onExtractProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return (null, "No APK or bundle file path was provided.");

        if (IsBundleExtension(rawPath))
            return PrepareBundle(rawPath, apkHandler, logger, preferredAbi, onExtractProgress, cancellationToken);

        var baseApk = apkHandler.InspectApk(rawPath, computeHash: true, onHashProgress: onHashProgress);
        cancellationToken.ThrowIfCancellationRequested();
        if (!baseApk.IsValid)
            return (null, baseApk.ValidationError ?? "Invalid APK file.");

        // If user double-clicked a non-base split part directly, look for its sibling base APK.
        if (baseApk.IsSplitPart)
        {
            var siblingBase = TryFindSiblingBaseApk(baseApk, apkHandler, logger);
            if (siblingBase is null)
            {
                return (null,
                    $"This file ({baseApk.FileName}) is only a split APK part ('{baseApk.SplitName}'), not base.apk. " +
                    $"Missing base.apk for package '{baseApk.PackageName}'. Open the complete .xapk/.apks bundle or double-click base.apk in the same folder.");
            }
            logger.Info("SplitBundle",
                $"Redirected split part '{baseApk.FileName}' to sibling base APK '{siblingBase.FileName}' for '{baseApk.PackageName}'.");
            return DiscoverAndAssembleSiblingSplits(siblingBase, apkHandler, logger, preferredAbi, cancellationToken);
        }

        // Check for sibling split APKs if this looks like a split base.
        if (baseApk.IsSplitBase)
        {
            return DiscoverAndAssembleSiblingSplits(baseApk, apkHandler, logger, preferredAbi, cancellationToken);
        }

        return (BuildSingle(baseApk, preferredAbi), null);
    }

    public static (PreparedInstallPackage? Package, string? ErrorMessage) PrepareBundle(
        string rawBundlePath,
        APKHandler apkHandler,
        Logger logger,
        string preferredAbi = "arm64-v8a",
        Action<ulong, ulong, string>? onExtractProgress = null,
        CancellationToken cancellationToken = default)
    {
        var (pathErr, canonicalPath) = NativeBridge.ValidatePath(rawBundlePath, requireExistingFile: true);
        if (pathErr != 0 || canonicalPath is null)
            return (null, "The bundle file could not be found or its path is invalid.");

        var tempDir = NativeBridge.CreateSecureTempDir("bundle");
        if (string.IsNullOrWhiteSpace(tempDir))
            return (null, "Could not create a secure temporary directory to extract the split bundle.");

        try
        {
            var extractedApks = new List<(string OriginalName, string NormalizedEntry, string Path)>();
            var extractedObbs = new List<ObbAsset>();
            XapkManifestMetadata? xapkMeta = null;
            long totalExtracted = 0;

            using (var fs = new FileStream(canonicalPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false))
            {
                if (archive.Entries.Count == 0)
                    throw new InvalidDataException("The bundle archive is empty.");
                if (archive.Entries.Count > MaxBundleEntries)
                    throw new InvalidDataException("The bundle archive exceeds the maximum allowed entry count.");

                // Validate entry safety and compute total bytes to extract up front for real progress reporting.
                var toExtract = new List<(ZipArchiveEntry Entry, string Normalized, bool IsApk, bool IsManifestJson, string? ObbPkg, string? ObbFile)>();
                ulong totalExpectedBytes = 0;
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var normalized = entry.FullName.Replace('\\', '/');
                    if (normalized.EndsWith('/')) continue;
                    if (IsUnsafeEntryName(normalized))
                        throw new InvalidDataException($"Bundle rejected: unsafe path entry '{normalized}'.");

                    if (normalized.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                    {
                        totalExpectedBytes += (ulong)Math.Max(0, entry.Length);
                        toExtract.Add((entry, normalized, true, false, null, null));
                    }
                    else if (TryParseObbEntry(normalized, out var obbPkg, out var obbFileName))
                    {
                        totalExpectedBytes += (ulong)Math.Max(0, entry.Length);
                        toExtract.Add((entry, normalized, false, false, obbPkg, obbFileName));
                    }
                    else if (string.Equals(normalized, "manifest.json", StringComparison.OrdinalIgnoreCase) &&
                             entry.Length > 0 && entry.Length <= MaxBundleManifestJsonBytes)
                    {
                        toExtract.Add((entry, normalized, false, true, null, null));
                    }
                }

                int apkIndex = 0;
                int obbIndex = 0;
                foreach (var item in toExtract)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (item.IsManifestJson)
                    {
                        xapkMeta = TryParseXapkManifestJson(item.Entry, logger);
                        continue;
                    }

                    if (item.IsApk)
                    {
                        var origName = Path.GetFileName(item.Normalized);
                        var safeBase = SanitizeFileName(origName);
                        if (string.IsNullOrWhiteSpace(safeBase)) safeBase = $"part_{apkIndex}.apk";
                        var destPath = Path.Combine(tempDir, $"{apkIndex:D3}_{safeBase}");
                        totalExtracted = ExtractEntryBounded(
                            item.Entry, destPath, totalExtracted, totalExpectedBytes, origName, onExtractProgress, cancellationToken);
                        extractedApks.Add((origName, item.Normalized, destPath));
                        apkIndex++;
                    }
                    else if (item.ObbPkg is not null && item.ObbFile is not null)
                    {
                        var obbDir = Path.Combine(tempDir, "obb", obbIndex.ToString("D3"));
                        Directory.CreateDirectory(obbDir);
                        var destPath = Path.Combine(obbDir, item.ObbFile);
                        totalExtracted = ExtractEntryBounded(
                            item.Entry, destPath, totalExtracted, totalExpectedBytes, item.ObbFile, onExtractProgress, cancellationToken);
                        extractedObbs.Add(new ObbAsset(item.ObbPkg, item.ObbFile, destPath));
                        obbIndex++;
                    }
                }
            }

            if (extractedApks.Count == 0)
                throw new InvalidDataException("No .apk files were found inside this bundle.");

            var inspected = new List<(string DisplayName, string NormalizedEntry, ApkMetadata Meta)>();
            foreach (var (origName, normalizedEntry, extractedPath) in extractedApks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var meta = apkHandler.InspectApk(extractedPath);
                if (!meta.IsValid)
                {
                    logger.Warn("SplitBundle", $"Skipping invalid APK '{origName}' inside bundle: {meta.ValidationError}");
                    continue;
                }
                inspected.Add((origName, normalizedEntry, meta));
            }

            if (inspected.Count == 0)
                throw new InvalidDataException("No valid APK files were found inside this bundle.");

            var baseItem = SelectBaseApk(inspected, xapkMeta?.PackageName);
            if (baseItem.Meta is null)
                throw new InvalidDataException("This bundle is missing base.apk (all APK files inside declare a split attribute).");

            var splits = inspected
                .Where(x => !ReferenceEquals(x.Meta, baseItem.Meta) &&
                            string.Equals(x.Meta.PackageName, baseItem.Meta.PackageName, StringComparison.Ordinal))
                .Select(x => (x.DisplayName, x.Meta))
                .ToList();

            // Detect any split APKs declared in XAPK manifest.json that are missing from the archive.
            var extraMissing = new List<string>();
            if (xapkMeta is not null && xapkMeta.DeclaredSplitFiles.Count > 0)
            {
                var presentFiles = new HashSet<string>(
                    extractedApks.Select(a => a.OriginalName),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var norm in extractedApks.Select(a => a.NormalizedEntry))
                    presentFiles.Add(norm);

                foreach (var declared in xapkMeta.DeclaredSplitFiles)
                {
                    var normalizedDeclared = declared.Replace('\\', '/');
                    var declaredLeaf = Path.GetFileName(normalizedDeclared);
                    if (!presentFiles.Contains(normalizedDeclared) && !presentFiles.Contains(declaredLeaf))
                    {
                        extraMissing.Add($"missing split file '{declaredLeaf}' declared in manifest.json");
                    }
                }
            }

            var assembled = AssemblePackage(
                baseItem.DisplayName,
                baseItem.Meta,
                splits,
                extractedObbs,
                extraMissing,
                manifestPackageName: xapkMeta?.PackageName,
                sourcePath: canonicalPath,
                tempDirectory: tempDir,
                isBundle: true,
                preferredAbi: preferredAbi,
                logger: logger);

            return (assembled, null);
        }
        catch (OperationCanceledException)
        {
            logger.Info("SplitBundle", $"Cancelled bundle extraction for '{Path.GetFileName(canonicalPath)}'; deleting temp folder.");
            SafeDeleteDir(tempDir);
            throw;
        }
        catch (Exception ex)
        {
            logger.Error("SplitBundle", $"Failed to extract bundle '{Path.GetFileName(canonicalPath)}'", ex);
            SafeDeleteDir(tempDir);
            return (null, $"Failed to read split bundle: {ex.Message}");
        }
    }

    private static (PreparedInstallPackage? Package, string? ErrorMessage) DiscoverAndAssembleSiblingSplits(
        ApkMetadata baseApk,
        APKHandler apkHandler,
        Logger logger,
        string preferredAbi,
        CancellationToken cancellationToken)
    {
        var dir = Path.GetDirectoryName(baseApk.FilePath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return (BuildSingle(baseApk, preferredAbi), null);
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
            cancellationToken.ThrowIfCancellationRequested();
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
            return (BuildSingle(baseApk, preferredAbi), null);
        }

        logger.Info("SplitBundle",
            $"Discovered {matchingSplits.Count} sibling split APK(s) for '{baseApk.PackageName}' in '{dir}'.");

        var assembled = AssemblePackage(
            baseApk.FileName,
            baseApk,
            matchingSplits,
            obbFiles: [],
            extraMissing: [],
            manifestPackageName: null,
            sourcePath: baseApk.FilePath,
            tempDirectory: null,
            isBundle: false,
            preferredAbi: preferredAbi,
            logger: logger);

        return (assembled, null);
    }

    private static ApkMetadata? TryFindSiblingBaseApk(ApkMetadata splitPart, APKHandler apkHandler, Logger logger)
    {
        var dir = Path.GetDirectoryName(splitPart.FilePath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;

        var fullSelf = Path.GetFullPath(splitPart.FilePath);
        var candidates = Directory.GetFiles(dir, "*.apk", SearchOption.TopDirectoryOnly)
            .Where(p => !string.Equals(Path.GetFullPath(p), fullSelf, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p =>
            {
                var name = Path.GetFileName(p);
                int score = 0;
                if (name.Equals("base.apk", StringComparison.OrdinalIgnoreCase)) score += 100;
                else if (name.Equals("base-master.apk", StringComparison.OrdinalIgnoreCase)) score += 90;
                else if (name.Contains("base", StringComparison.OrdinalIgnoreCase)) score += 30;
                if (name.Contains(splitPart.PackageName, StringComparison.OrdinalIgnoreCase)) score += 50;
                return score;
            })
            .Take(MaxSiblingCandidates);

        foreach (var candidate in candidates)
        {
            if (!TryPeekSplitManifest(candidate, out var pkg, out var splitName)) continue;
            if (!string.Equals(pkg, splitPart.PackageName, StringComparison.Ordinal)) continue;
            if (!string.IsNullOrWhiteSpace(splitName)) continue;

            var meta = apkHandler.InspectApk(candidate);
            if (meta.IsValid) return meta;
            logger.Warn("SplitBundle", $"Skipping invalid sibling base '{Path.GetFileName(candidate)}': {meta.ValidationError}");
        }
        return null;
    }

    private static (string DisplayName, string NormalizedEntry, ApkMetadata Meta) SelectBaseApk(
        List<(string DisplayName, string NormalizedEntry, ApkMetadata Meta)> inspected,
        string? manifestPackageName)
    {
        var baseCandidates = inspected
            .Where(x => string.IsNullOrWhiteSpace(x.Meta.SplitName))
            .ToList();
        if (baseCandidates.Count == 0) return default;
        if (baseCandidates.Count == 1) return baseCandidates[0];

        return baseCandidates
            .OrderByDescending(x =>
            {
                int score = 0;
                if (!string.IsNullOrWhiteSpace(manifestPackageName) &&
                    string.Equals(x.Meta.PackageName, manifestPackageName, StringComparison.Ordinal))
                    score += 1000;
                if (x.DisplayName.Equals("base.apk", StringComparison.OrdinalIgnoreCase)) score += 200;
                else if (x.DisplayName.Equals("base-master.apk", StringComparison.OrdinalIgnoreCase)) score += 180;
                else if (x.DisplayName.StartsWith("base-", StringComparison.OrdinalIgnoreCase)) score += 100;
                if (!string.IsNullOrWhiteSpace(x.Meta.LaunchActivity)) score += 50;
                return score;
            })
            .ThenByDescending(x => x.Meta.FileSizeBytes)
            .First();
    }

    private static PreparedInstallPackage BuildSingle(ApkMetadata baseApk, string preferredAbi = "arm64-v8a")
    {
        var missing = EvaluateMissingSplits(
            baseApk,
            hasPreferredAbi: baseApk.SupportedAbis.Contains(preferredAbi, StringComparer.OrdinalIgnoreCase),
            effectiveAbis: baseApk.SupportedAbis,
            splitParts: [],
            extraMissing: [],
            preferredAbi: preferredAbi);

        return new PreparedInstallPackage
        {
            EffectiveApk = baseApk,
            ApkPaths = [baseApk.FilePath],
            IncludedSplits = [],
            SkippedSplits = [],
            ObbFiles = [],
            SplitParts = [new SplitPartInfo(baseApk.FileName, baseApk.SplitName, SplitPartKind.Base, null, true,
                baseApk.IsStandaloneApk ? "standalone APK" : "base APK")],
            MissingRequiredSplits = missing,
            SourcePath = baseApk.FilePath,
            TempDirectory = null,
            IsBundle = false
        };
    }

    private static PreparedInstallPackage AssemblePackage(
        string baseDisplayName,
        ApkMetadata baseApk,
        List<(string DisplayName, ApkMetadata Meta)> splitCandidates,
        IReadOnlyList<ObbAsset> obbFiles,
        IReadOnlyList<string> extraMissing,
        string? manifestPackageName,
        string sourcePath,
        string? tempDirectory,
        bool isBundle,
        string preferredAbi,
        Logger logger)
    {
        var selectedPaths = new List<string> { baseApk.FilePath };
        var includedSplits = new List<string>();
        var skippedSplits = new List<string>();
        var splitParts = new List<SplitPartInfo>
        {
            new(baseDisplayName, baseApk.SplitName, SplitPartKind.Base, null, true, "base APK")
        };

        var mergedLibs = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        MergeLibs(mergedLibs, baseApk.NativeLibrariesByAbi);

        var skippedNativeAbis = new HashSet<string>(StringComparer.Ordinal);
        bool hasPreferredAbi = baseApk.SupportedAbis.Contains(preferredAbi, StringComparer.OrdinalIgnoreCase);

        foreach (var (displayName, meta) in splitCandidates)
        {
            var (kind, qualifier) = ClassifySplitPart(displayName, meta);

            if (meta.SupportedAbis.Count > 0)
            {
                if (meta.SupportedAbis.Contains(preferredAbi, StringComparer.OrdinalIgnoreCase))
                {
                    hasPreferredAbi = true;
                    selectedPaths.Add(meta.FilePath);
                    includedSplits.Add(displayName);
                    splitParts.Add(new SplitPartInfo(displayName, meta.SplitName, SplitPartKind.Architecture, preferredAbi, true, $"selected {preferredAbi} native libs"));
                    MergeLibs(mergedLibs, meta.NativeLibrariesByAbi);
                }
                else
                {
                    foreach (var abi in meta.SupportedAbis) skippedNativeAbis.Add(abi);
                    var reason = $"unsupported ABI: {string.Join(", ", meta.SupportedAbis)}";
                    skippedSplits.Add($"{displayName} ({reason})");
                    splitParts.Add(new SplitPartInfo(displayName, meta.SplitName, SplitPartKind.Architecture, qualifier ?? meta.SupportedAbis[0], false, reason));
                }
            }
            else if (kind == SplitPartKind.Architecture &&
                     !string.Equals(qualifier, preferredAbi, StringComparison.OrdinalIgnoreCase))
            {
                var reason = $"foreign ABI config split: {meta.SplitName ?? displayName}";
                skippedSplits.Add($"{displayName} ({reason})");
                splitParts.Add(new SplitPartInfo(displayName, meta.SplitName, SplitPartKind.Architecture, qualifier, false, reason));
            }
            else
            {
                selectedPaths.Add(meta.FilePath);
                includedSplits.Add(displayName);
                splitParts.Add(new SplitPartInfo(displayName, meta.SplitName, kind, qualifier, true,
                    kind switch
                    {
                        SplitPartKind.Density => $"density split ({qualifier ?? "config"})",
                        SplitPartKind.Language => $"language split ({qualifier ?? "config"})",
                        SplitPartKind.Architecture => $"architecture split ({qualifier ?? preferredAbi})",
                        _ => "feature/asset split"
                    }));
                MergeLibs(mergedLibs, meta.NativeLibrariesByAbi);
            }
        }

        // If no compatible native ABI was found anywhere, surface the skipped ABIs so compatibility
        // checks report the exact unsupported ABI(s) instead of claiming no native libs existed.
        if (!hasPreferredAbi && mergedLibs.Count == 0 && skippedNativeAbis.Count > 0)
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

        var missingRequired = EvaluateMissingSplits(
            effectiveApk,
            hasPreferredAbi,
            effectiveAbis,
            splitParts,
            extraMissing,
            preferredAbi);

        logger.Info("SplitBundle",
            $"Prepared '{baseApk.PackageName}': {selectedPaths.Count} APK(s) selected ({includedSplits.Count} split(s) included, {skippedSplits.Count} skipped, {obbFiles.Count} OBB(s), missing={missingRequired.Count}).");
        foreach (var p in splitParts)
        {
            logger.Info("SplitBundle",
                $"  Split [{p.Kind}{(string.IsNullOrEmpty(p.Qualifier) ? "" : $":{p.Qualifier}")}] '{p.FileName}' -> {(p.Included ? "INCLUDE" : "SKIP")} ({p.Reason})");
        }
        foreach (var m in missingRequired)
        {
            logger.Warn("SplitBundle", $"Missing required split: {m}");
        }

        return new PreparedInstallPackage
        {
            EffectiveApk = effectiveApk,
            ApkPaths = selectedPaths,
            IncludedSplits = includedSplits,
            SkippedSplits = skippedSplits,
            ObbFiles = obbFiles,
            SplitParts = splitParts,
            MissingRequiredSplits = missingRequired,
            ManifestPackageName = manifestPackageName,
            SourcePath = sourcePath,
            TempDirectory = tempDirectory,
            IsBundle = isBundle
        };
    }

    public static (SplitPartKind Kind, string? Qualifier) ClassifySplitPart(string displayName, ApkMetadata meta)
    {
        if (string.IsNullOrWhiteSpace(meta.SplitName))
            return (SplitPartKind.Base, null);

        // Prefer real native library entries inside the APK archive.
        if (meta.SupportedAbis.Count > 0)
            return (SplitPartKind.Architecture, meta.SupportedAbis[0]);

        var token = ExtractSplitQualifier(meta.SplitName, displayName);
        if (!string.IsNullOrWhiteSpace(token))
        {
            foreach (var (abiTok, canonical) in AbiTokenMap)
            {
                if (token.Equals(abiTok, StringComparison.OrdinalIgnoreCase) ||
                    token.Contains(abiTok, StringComparison.OrdinalIgnoreCase))
                {
                    return (SplitPartKind.Architecture, canonical);
                }
            }

            if (DensityQualifiers.Contains(token))
                return (SplitPartKind.Density, token.ToLowerInvariant());

            if (!NonLanguageTokens.Contains(token) && LanguageQualifierRegex.IsMatch(token))
                return (SplitPartKind.Language, token.ToLowerInvariant());
        }

        return (SplitPartKind.FeatureOrAsset, token);
    }

    private static string? ExtractSplitQualifier(string? splitName, string displayName)
    {
        foreach (var raw in new[] { splitName, Path.GetFileNameWithoutExtension(displayName) })
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var s = raw.Trim();

            var cfgIdx = s.LastIndexOf("config.", StringComparison.OrdinalIgnoreCase);
            if (cfgIdx >= 0 && cfgIdx + 7 < s.Length)
                return s[(cfgIdx + 7)..];

            var dashIdx = s.LastIndexOf('-');
            if (dashIdx >= 0 && dashIdx + 1 < s.Length)
                return s[(dashIdx + 1)..];

            var dotIdx = s.LastIndexOf('.');
            if (dotIdx >= 0 && dotIdx + 1 < s.Length)
                return s[(dotIdx + 1)..];

            return s;
        }
        return null;
    }

    private static List<string> EvaluateMissingSplits(
        ApkMetadata effectiveApk,
        bool hasPreferredAbi,
        IReadOnlyList<string> effectiveAbis,
        IReadOnlyList<SplitPartInfo> splitParts,
        IReadOnlyList<string> extraMissing,
        string preferredAbi)
    {
        var missing = new List<string>(extraMissing);

        if (effectiveApk.RequiresAbiSplit && !hasPreferredAbi && effectiveAbis.Count == 0)
        {
            var msg = $"{preferredAbi} architecture split APK (e.g. split_config.arm64_v8a.apk / config.arm64_v8a.apk)";
            if (!missing.Contains(msg, StringComparer.OrdinalIgnoreCase))
                missing.Add(msg);
        }

        if (effectiveApk.RequiresDensitySplit &&
            !splitParts.Any(p => p.Included && p.Kind == SplitPartKind.Density))
        {
            var msg = "screen density split APK (e.g. split_config.xhdpi.apk / config.xxhdpi.apk)";
            if (!missing.Contains(msg, StringComparer.OrdinalIgnoreCase))
                missing.Add(msg);
        }

        if (effectiveApk.RequiresLanguageSplit &&
            !splitParts.Any(p => p.Included && p.Kind == SplitPartKind.Language))
        {
            var msg = "language split APK (e.g. split_config.en.apk / config.en.apk)";
            if (!missing.Contains(msg, StringComparer.OrdinalIgnoreCase))
                missing.Add(msg);
        }

        return missing;
    }

    private static XapkManifestMetadata? TryParseXapkManifestJson(ZipArchiveEntry entry, Logger logger)
    {
        try
        {
            using var s = entry.Open();
            using var ms = new MemoryStream((int)Math.Min(entry.Length, 64 * 1024));
            var buf = new byte[4096];
            int total = 0, read;
            while ((read = s.Read(buf, 0, buf.Length)) > 0)
            {
                total += read;
                if (total > MaxBundleManifestJsonBytes) return null;
                ms.Write(buf, 0, read);
            }

            using var doc = JsonDocument.Parse(ms.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string? pkg = root.TryGetProperty("package_name", out var pEl) && pEl.ValueKind == JsonValueKind.String
                ? pEl.GetString()
                : null;

            var declared = new List<string>();
            if (root.TryGetProperty("split_apks", out var splitsEl) && splitsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in splitsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (item.TryGetProperty("file", out var fEl) && fEl.ValueKind == JsonValueKind.String)
                    {
                        var f = fEl.GetString();
                        if (!string.IsNullOrWhiteSpace(f) && !IsUnsafeEntryName(f.Replace('\\', '/')))
                            declared.Add(f);
                    }
                }
            }
            return new XapkManifestMetadata(pkg, declared);
        }
        catch (Exception ex)
        {
            logger.Warn("SplitBundle", $"Ignoring unreadable bundle manifest.json: {ex.Message}");
            return null;
        }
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

    private static long ExtractEntryBounded(
        ZipArchiveEntry entry,
        string destPath,
        long totalSoFar,
        ulong totalExpectedBytes,
        string entryLabel,
        Action<ulong, ulong, string>? onExtractProgress,
        CancellationToken cancellationToken)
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
            cancellationToken.ThrowIfCancellationRequested();
            total += read;
            if (total > MaxExtractedBytes)
                throw new InvalidDataException("Bundle exceeded decompressed safety limit.");
            dst.Write(buf, 0, read);
            if (onExtractProgress is not null && totalExpectedBytes > 0)
                onExtractProgress((ulong)total, totalExpectedBytes, entryLabel);
        }
        return total;
    }

    private static void SafeDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }

    private static string SanitizeFileName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return cleaned.Length > 120 ? cleaned[..120] : cleaned;
    }
}
