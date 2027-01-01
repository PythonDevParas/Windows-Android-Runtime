using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using WAR.Core;

namespace WAR.Tests.ApkValidation;

internal static class ApkValidationTests
{
    public static void RunAll()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "war-apk-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        using var logger = new Logger(Path.Combine(tempDir, "logs"));
        var handler = new APKHandler(logger);

        try
        {
            // 1. Valid arm64-v8a APK
            var validApk = Path.Combine(tempDir, "sample app.apk");
            WriteSyntheticApk(
                validApk,
                packageName: "org.war.sample",
                appLabel: "WAR Sample",
                versionName: "2.1.0",
                versionCode: 42,
                minSdk: 24,
                targetSdk: 30,
                activityName: ".MainActivity",
                abis: ["arm64-v8a", "armeabi-v7a"],
                permissions: ["android.permission.INTERNET"],
                debuggable: true,
                extraEntries: [("classes.dex", [0x64, 0x65, 0x78, 0x0A])]);

            var meta = handler.InspectApk(validApk);
            TestRunner.AssertTrue(meta.IsValid, $"Valid APK rejected: {meta.ValidationError}");
            TestRunner.AssertEqual("org.war.sample", meta.PackageName, "packageName");
            TestRunner.AssertEqual("WAR Sample", meta.ApplicationName, "appName");
            TestRunner.AssertEqual("2.1.0", meta.VersionName, "versionName");
            TestRunner.AssertEqual(42L, meta.VersionCode, "versionCode");
            TestRunner.AssertEqual(24, meta.MinSdkVersion, "minSdk");
            TestRunner.AssertEqual(30, meta.TargetSdkVersion, "targetSdk");
            TestRunner.AssertEqual("org.war.sample.MainActivity", meta.LaunchActivity, "launchActivity");
            TestRunner.AssertTrue(meta.SupportedAbis.Contains("arm64-v8a"), "arm64-v8a ABI detected");
            TestRunner.AssertTrue(meta.RequestedPermissions.Contains("android.permission.INTERNET"), "INTERNET permission detected");
            TestRunner.AssertTrue(meta.IsDebuggable, "debuggable flag detected");
            TestRunner.AssertEqual(64, meta.Sha256Hex.Length, "SHA-256 hex length");
            Console.WriteLine("  OK: Valid ARM64 APK inspection (path with spaces)");

            // 2. Pure DEX APK (no native libs)
            var pureDex = Path.Combine(tempDir, "pure.apk");
            WriteSyntheticApk(pureDex, "org.war.pure", "Pure DEX", "1.0", 1, 21, 30, "org.war.pure.Start", [], [], false, [("classes.dex", [1, 2, 3, 4])]);
            var pureMeta = handler.InspectApk(pureDex);
            TestRunner.AssertTrue(pureMeta.IsValid, "Pure DEX APK should be valid");
            TestRunner.AssertEqual(0, pureMeta.SupportedAbis.Count, "No native ABIs");
            Console.WriteLine("  OK: Pure DEX APK inspection");

            // 3. Invalid non-ZIP file
            var corrupt = Path.Combine(tempDir, "corrupt.apk");
            File.WriteAllText(corrupt, "this is definitely not an apk");
            var corruptMeta = handler.InspectApk(corrupt);
            TestRunner.AssertTrue(!corruptMeta.IsValid, "Corrupt APK must be rejected");
            Console.WriteLine("  OK: Corrupt APK rejected");

            // 4. ZIP missing AndroidManifest.xml
            var noManifest = Path.Combine(tempDir, "nomanifest.apk");
            using (var z = ZipFile.Open(noManifest, ZipArchiveMode.Create))
            {
                var e = z.CreateEntry("classes.dex");
                using var s = e.Open();
                s.Write([1, 2, 3, 4]);
            }
            var noManMeta = handler.InspectApk(noManifest);
            TestRunner.AssertTrue(!noManMeta.IsValid, "APK missing manifest must be rejected");
            Console.WriteLine("  OK: Missing AndroidManifest.xml rejected");

            // 5. Path traversal entry inside APK ZIP
            var traversal = Path.Combine(tempDir, "evil.apk");
            WriteSyntheticApk(traversal, "org.war.evil", "Evil", "1.0", 1, 21, 30, ".Main", [], [], false, [("../escape.so", [0])]);
            var travMeta = handler.InspectApk(traversal);
            TestRunner.AssertTrue(!travMeta.IsValid, "Path traversal APK must be rejected");
            Console.WriteLine("  OK: ZIP path-traversal entry rejected");

            // 6. Non-.apk extension (.xapk) clearly rejected
            var xapk = Path.Combine(tempDir, "bundle.xapk");
            File.WriteAllBytes(xapk, [0x50, 0x4B, 0x03, 0x04]);
            var xapkMeta = handler.InspectApk(xapk);
            TestRunner.AssertTrue(!xapkMeta.IsValid, ".xapk should be rejected by single-APK inspector");
            TestRunner.AssertTrue(xapkMeta.ValidationError!.Contains(".xapk"), "Error explains .xapk clearly");
            Console.WriteLine("  OK: Unsupported .xapk extension clearly reported");

            // 7. Missing file
            var missingMeta = handler.InspectApk(Path.Combine(tempDir, "does-not-exist.apk"));
            TestRunner.AssertTrue(!missingMeta.IsValid, "Missing APK must be rejected");
            Console.WriteLine("  OK: Missing file rejected");

            // 8. Split-base APK (like FFI.apk: requiredSplitTypes=base__abi, zero .so files)
            var splitBaseDir = Path.Combine(tempDir, "split-only");
            Directory.CreateDirectory(splitBaseDir);
            var splitBase = Path.Combine(splitBaseDir, "base.apk");
            WriteSyntheticApk(splitBase, "org.war.split", "Split Game", "1.0", 1, 21, 30, ".Main", [], [], false,
                [("classes.dex", [1, 2, 3])], requiredSplitTypes: "base__abi");
            var (baseOnlyPkg, baseOnlyErr) = SplitBundleHandler.PrepareForInstall(splitBase, handler, logger);
            using (baseOnlyPkg)
            {
                TestRunner.AssertTrue(baseOnlyPkg is not null && baseOnlyErr is null, "Split base prepared for compat check");
                TestRunner.AssertTrue(baseOnlyPkg!.EffectiveApk.RequiresAbiSplit, "RequiresAbiSplit parsed from manifest");
                TestRunner.AssertEqual(0, baseOnlyPkg.EffectiveApk.SupportedAbis.Count, "No native ABIs in bare split base");
            }
            Console.WriteLine("  OK: Split-base APK missing ABI split detected");

            // 9. Sibling split auto-discovery (arm64-v8a selected, armeabi-v7a skipped)
            var siblingDir = Path.Combine(tempDir, "sibling-splits");
            Directory.CreateDirectory(siblingDir);
            var sibBase = Path.Combine(siblingDir, "game.apk");
            WriteSyntheticApk(sibBase, "org.war.sib", "Sibling Game", "1.0", 1, 21, 30, ".Main", [], [], false,
                [("classes.dex", [1, 2, 3])], requiredSplitTypes: "base__abi");
            WriteSyntheticApk(Path.Combine(siblingDir, "split_config.arm64_v8a.apk"), "org.war.sib", "Sibling Game", "1.0", 1, 21, 30, "",
                [], [], false, [("lib/arm64-v8a/libthor_utils.so", [0x7F, (byte)'E', (byte)'L', (byte)'F'])], splitName: "config.arm64_v8a");
            WriteSyntheticApk(Path.Combine(siblingDir, "split_config.armeabi_v7a.apk"), "org.war.sib", "Sibling Game", "1.0", 1, 21, 30, "",
                [], [], false, [("lib/armeabi-v7a/libthor_utils.so", [0x7F, (byte)'E', (byte)'L', (byte)'F'])], splitName: "config.armeabi_v7a");
            var (sibPkg, sibErr) = SplitBundleHandler.PrepareForInstall(sibBase, handler, logger);
            using (sibPkg)
            {
                TestRunner.AssertTrue(sibPkg is not null && sibErr is null, $"Sibling split assembly failed: {sibErr}");
                TestRunner.AssertTrue(sibPkg!.IsSplitInstall && sibPkg.ApkPaths.Count == 2, "Selected base + arm64-v8a split only");
                TestRunner.AssertEqual(1, sibPkg.SkippedSplits.Count, "Skipped armeabi-v7a split");
                TestRunner.AssertTrue(sibPkg.EffectiveApk.SupportedAbis.Contains("arm64-v8a"), "Merged arm64-v8a ABI present");
                TestRunner.AssertTrue(sibPkg.EffectiveApk.NativeLibrariesByAbi!["arm64-v8a"].Contains("libthor_utils.so"), "Exact .so filename tracked");
            }
            Console.WriteLine("  OK: Sibling split discovery (arm64-v8a selected, armeabi-v7a skipped)");

            // 10. Valid .xapk bundle extraction with OBB + safe cleanup
            var xapkSrcDir = Path.Combine(tempDir, "xapk-src");
            Directory.CreateDirectory(xapkSrcDir);
            var xbBase = Path.Combine(xapkSrcDir, "base.apk");
            var xbArm64 = Path.Combine(xapkSrcDir, "split_config.arm64_v8a.apk");
            var xbArm32 = Path.Combine(xapkSrcDir, "split_config.armeabi_v7a.apk");
            WriteSyntheticApk(xbBase, "org.war.bundle", "Bundle Game", "1.0", 1, 21, 30, ".Main", [], [], false,
                [("classes.dex", [1, 2, 3])], requiredSplitTypes: "base__abi");
            WriteSyntheticApk(xbArm64, "org.war.bundle", "Bundle Game", "1.0", 1, 21, 30, "",
                [], [], false, [("lib/arm64-v8a/libthor_utils.so", [0x7F, (byte)'E', (byte)'L', (byte)'F'])], splitName: "config.arm64_v8a");
            WriteSyntheticApk(xbArm32, "org.war.bundle", "Bundle Game", "1.0", 1, 21, 30, "",
                [], [], false, [("lib/armeabi-v7a/libthor_utils.so", [0x7F, (byte)'E', (byte)'L', (byte)'F'])], splitName: "config.armeabi_v7a");
            var validXapk = Path.Combine(tempDir, "game.xapk");
            using (var z = ZipFile.Open(validXapk, ZipArchiveMode.Create))
            {
                z.CreateEntryFromFile(xbBase, "com.war.bundle.apk");
                z.CreateEntryFromFile(xbArm64, "config.arm64_v8a.apk");
                z.CreateEntryFromFile(xbArm32, "config.armeabi_v7a.apk");
                var obb = z.CreateEntry("Android/obb/org.war.bundle/main.1.org.war.bundle.obb");
                using var os = obb.Open();
                os.Write([1, 2, 3, 4]);
            }
            string? xapkTemp = null;
            var (bundlePkg, bundleErr) = SplitBundleHandler.PrepareForInstall(validXapk, handler, logger);
            using (bundlePkg)
            {
                TestRunner.AssertTrue(bundlePkg is not null && bundleErr is null, $"XAPK bundle failed: {bundleErr}");
                xapkTemp = bundlePkg!.TempDirectory;
                TestRunner.AssertTrue(bundlePkg.IsBundle && bundlePkg.ApkPaths.Count == 2, "XAPK selected base + arm64-v8a");
                TestRunner.AssertEqual(1, bundlePkg.SkippedSplits.Count, "XAPK skipped armeabi-v7a");
                TestRunner.AssertEqual(1, bundlePkg.ObbFiles.Count, "XAPK extracted OBB asset");
                TestRunner.AssertTrue(bundlePkg.EffectiveApk.NativeLibrariesByAbi!["arm64-v8a"].Contains("libthor_utils.so"), "XAPK tracked libthor_utils.so");
            }
            TestRunner.AssertTrue(string.IsNullOrEmpty(xapkTemp) || !Directory.Exists(xapkTemp), "XAPK temp dir cleaned up on dispose");
            Console.WriteLine("  OK: XAPK bundle extraction, ABI filtering, OBB extraction, and cleanup");

            // 11. Malicious .xapk with path traversal rejected
            var evilXapk = Path.Combine(tempDir, "evil.xapk");
            using (var z = ZipFile.Open(evilXapk, ZipArchiveMode.Create))
            {
                var e = z.CreateEntry("../escape.apk");
                using var s = e.Open();
                s.Write([0x50, 0x4B, 0x03, 0x04]);
            }
            var (evilPkg, evilErr) = SplitBundleHandler.PrepareForInstall(evilXapk, handler, logger);
            TestRunner.AssertTrue(evilPkg is null && !string.IsNullOrWhiteSpace(evilErr), "Traversal XAPK must be rejected");
            Console.WriteLine("  OK: Malicious XAPK path traversal rejected");

            // 12. Standalone APK vs Split Base classification
            var (standalonePkg, standaloneErr) = SplitBundleHandler.PrepareForInstall(validApk, handler, logger);
            using (standalonePkg)
            {
                TestRunner.AssertTrue(standalonePkg is not null && standaloneErr is null, "Standalone APK prepared");
                TestRunner.AssertTrue(standalonePkg!.IsStandaloneApk && !standalonePkg.EffectiveApk.IsSplitBase, "Standalone APK detected");
                TestRunner.AssertTrue(!standalonePkg.IsIncomplete, "Standalone APK is complete");
                TestRunner.AssertEqual(SplitPartKind.Base, standalonePkg.SplitParts[0].Kind, "Single APK classified as Base");
            }
            Console.WriteLine("  OK: Standalone APK detection");

            // 13. Full .xapk with manifest.json, base, arm64-v8a, armeabi-v7a, language, density, OBB & extract progress
            var richSrcDir = Path.Combine(tempDir, "rich-xapk-src");
            Directory.CreateDirectory(richSrcDir);
            var rBase = Path.Combine(richSrcDir, "base.apk");
            var rArm64 = Path.Combine(richSrcDir, "config.arm64_v8a.apk");
            var rArm32 = Path.Combine(richSrcDir, "config.armeabi_v7a.apk");
            var rEn = Path.Combine(richSrcDir, "config.en.apk");
            var rXhdpi = Path.Combine(richSrcDir, "config.xhdpi.apk");
            WriteSyntheticApk(rBase, "org.war.rich", "Rich Game", "2.0", 20, 24, 30, ".Main", [], [], false,
                [("classes.dex", new byte[128 * 1024])], requiredSplitTypes: "base__abi,base__density,base__language");
            WriteSyntheticApk(rArm64, "org.war.rich", "Rich Game", "2.0", 20, 24, 30, "", [], [], false,
                [("lib/arm64-v8a/libgame.so", [0x7F, (byte)'E', (byte)'L', (byte)'F'])], splitName: "config.arm64_v8a");
            WriteSyntheticApk(rArm32, "org.war.rich", "Rich Game", "2.0", 20, 24, 30, "", [], [], false,
                [("lib/armeabi-v7a/libgame.so", [0x7F, (byte)'E', (byte)'L', (byte)'F'])], splitName: "config.armeabi_v7a");
            WriteSyntheticApk(rEn, "org.war.rich", "Rich Game", "2.0", 20, 24, 30, "", [], [], false,
                [("resources.arsc", [1, 2, 3, 4])], splitName: "config.en");
            WriteSyntheticApk(rXhdpi, "org.war.rich", "Rich Game", "2.0", 20, 24, 30, "", [], [], false,
                [("resources.arsc", [5, 6, 7, 8])], splitName: "config.xhdpi");
            var richXapk = Path.Combine(tempDir, "rich.xapk");
            using (var z = ZipFile.Open(richXapk, ZipArchiveMode.Create))
            {
                z.CreateEntryFromFile(rBase, "base.apk");
                z.CreateEntryFromFile(rArm64, "config.arm64_v8a.apk");
                z.CreateEntryFromFile(rArm32, "config.armeabi_v7a.apk");
                z.CreateEntryFromFile(rEn, "config.en.apk");
                z.CreateEntryFromFile(rXhdpi, "config.xhdpi.apk");
                var mf = z.CreateEntry("manifest.json");
                using (var ms = new StreamWriter(mf.Open()))
                {
                    ms.Write("""
                        {"package_name":"org.war.rich","split_apks":[
                          {"file":"base.apk","id":"base"},
                          {"file":"config.arm64_v8a.apk","id":"config.arm64_v8a"},
                          {"file":"config.armeabi_v7a.apk","id":"config.armeabi_v7a"},
                          {"file":"config.en.apk","id":"config.en"},
                          {"file":"config.xhdpi.apk","id":"config.xhdpi"}
                        ]}
                        """);
                }
            }
            int extractTicks = 0;
            string? richTemp = null;
            var (richPkg, richErr) = SplitBundleHandler.PrepareForInstall(
                richXapk, handler, logger,
                onExtractProgress: (done, total, _) => { if (done > 0 && total > 0) extractTicks++; });
            using (richPkg)
            {
                TestRunner.AssertTrue(richPkg is not null && richErr is null, $"Rich XAPK failed: {richErr}");
                richTemp = richPkg!.TempDirectory;
                TestRunner.AssertTrue(!richPkg.IsIncomplete, $"Rich XAPK should be complete, missing: {string.Join(", ", richPkg.MissingRequiredSplits)}");
                TestRunner.AssertTrue(extractTicks > 0, "Extraction progress callback fired");
                TestRunner.AssertEqual(4, richPkg.ApkPaths.Count, "Selected base + arm64 + en + xhdpi");
                TestRunner.AssertTrue(richPkg.SplitParts.Any(p => p.Kind == SplitPartKind.Base && p.Included), "Base classified");
                TestRunner.AssertTrue(richPkg.SplitParts.Any(p => p.Kind == SplitPartKind.Architecture && p.Qualifier == "arm64-v8a" && p.Included), "arm64-v8a included");
                TestRunner.AssertTrue(richPkg.SplitParts.Any(p => p.Kind == SplitPartKind.Architecture && p.Qualifier == "armeabi-v7a" && !p.Included), "armeabi-v7a skipped");
                TestRunner.AssertTrue(richPkg.SplitParts.Any(p => p.Kind == SplitPartKind.Language && p.Qualifier == "en" && p.Included), "Language split classified");
                TestRunner.AssertTrue(richPkg.SplitParts.Any(p => p.Kind == SplitPartKind.Density && p.Qualifier == "xhdpi" && p.Included), "Density split classified");
                TestRunner.AssertEqual("org.war.rich", richPkg.ManifestPackageName, "manifest.json package read");
                var summary = richPkg.FormatSplitSummary();
                TestRunner.AssertTrue(summary.Contains("base") && summary.Contains("arm64-v8a") && summary.Contains("density") && summary.Contains("language"),
                    $"Summary unexpected: {summary}");
            }
            TestRunner.AssertTrue(string.IsNullOrEmpty(richTemp) || !Directory.Exists(richTemp), "Rich XAPK temp dir cleaned up");
            Console.WriteLine("  OK: Full XAPK classification (base/abi/lang/density), manifest.json, progress, and cleanup");

            // 14. Bundletool .apks layout (splits/base-master.apk, base-arm64_v8a.apk, base-en.apk, base-xxhdpi.apk)
            var apksFile = Path.Combine(tempDir, "bundletool.apks");
            var btXxhdpi = Path.Combine(richSrcDir, "base-xxhdpi.apk");
            WriteSyntheticApk(btXxhdpi, "org.war.rich", "Rich Game", "2.0", 20, 24, 30, "", [], [], false,
                [("resources.arsc", [9, 8, 7])], splitName: "config.xxhdpi");
            using (var z = ZipFile.Open(apksFile, ZipArchiveMode.Create))
            {
                z.CreateEntryFromFile(rBase, "splits/base-master.apk");
                z.CreateEntryFromFile(rArm64, "splits/base-arm64_v8a.apk");
                z.CreateEntryFromFile(rEn, "splits/base-en.apk");
                z.CreateEntryFromFile(btXxhdpi, "splits/base-xxhdpi.apk");
            }
            var (apksPkg, apksErr) = SplitBundleHandler.PrepareForInstall(apksFile, handler, logger);
            using (apksPkg)
            {
                TestRunner.AssertTrue(apksPkg is not null && apksErr is null, $".apks failed: {apksErr}");
                TestRunner.AssertTrue(!apksPkg!.IsIncomplete, ".apks bundle complete");
                TestRunner.AssertEqual(4, apksPkg.ApkPaths.Count, ".apks selected 4 APKs");
                TestRunner.AssertTrue(apksPkg.SplitParts.Any(p => p.Kind == SplitPartKind.Density && p.Qualifier == "xxhdpi"), "xxhdpi density classified");
            }
            Console.WriteLine("  OK: Bundletool .apks format extraction and classification");

            // 15. Incomplete bundles: missing base.apk, missing density, missing language, missing manifest.json split
            var noBaseXapk = Path.Combine(tempDir, "nobase.xapk");
            using (var z = ZipFile.Open(noBaseXapk, ZipArchiveMode.Create))
            {
                z.CreateEntryFromFile(rArm64, "config.arm64_v8a.apk");
            }
            var (noBasePkg, noBaseErr) = SplitBundleHandler.PrepareForInstall(noBaseXapk, handler, logger);
            TestRunner.AssertTrue(noBasePkg is null && noBaseErr!.Contains("base.apk", StringComparison.OrdinalIgnoreCase),
                $"Expected missing base.apk error, got: {noBaseErr}");

            var noDensityXapk = Path.Combine(tempDir, "nodensity.xapk");
            using (var z = ZipFile.Open(noDensityXapk, ZipArchiveMode.Create))
            {
                z.CreateEntryFromFile(rBase, "base.apk");
                z.CreateEntryFromFile(rArm64, "config.arm64_v8a.apk");
                z.CreateEntryFromFile(rEn, "config.en.apk");
            }
            var (noDensPkg, _) = SplitBundleHandler.PrepareForInstall(noDensityXapk, handler, logger);
            using (noDensPkg)
            {
                TestRunner.AssertTrue(noDensPkg is not null && noDensPkg.IsIncomplete, "Missing density split flagged incomplete");
                TestRunner.AssertTrue(noDensPkg!.MissingRequiredSplits.Any(m => m.Contains("density", StringComparison.OrdinalIgnoreCase)),
                    "Missing density split clearly identified");
            }

            var noLangXapk = Path.Combine(tempDir, "nolang.xapk");
            using (var z = ZipFile.Open(noLangXapk, ZipArchiveMode.Create))
            {
                z.CreateEntryFromFile(rBase, "base.apk");
                z.CreateEntryFromFile(rArm64, "config.arm64_v8a.apk");
                z.CreateEntryFromFile(rXhdpi, "config.xhdpi.apk");
            }
            var (noLangPkg, _) = SplitBundleHandler.PrepareForInstall(noLangXapk, handler, logger);
            using (noLangPkg)
            {
                TestRunner.AssertTrue(noLangPkg is not null && noLangPkg.IsIncomplete, "Missing language split flagged incomplete");
                TestRunner.AssertTrue(noLangPkg!.MissingRequiredSplits.Any(m => m.Contains("language", StringComparison.OrdinalIgnoreCase)),
                    "Missing language split clearly identified");
            }

            var manifestMissXapk = Path.Combine(tempDir, "manifestmiss.xapk");
            using (var z = ZipFile.Open(manifestMissXapk, ZipArchiveMode.Create))
            {
                z.CreateEntryFromFile(rBase, "base.apk");
                z.CreateEntryFromFile(rArm64, "config.arm64_v8a.apk");
                z.CreateEntryFromFile(rEn, "config.en.apk");
                z.CreateEntryFromFile(rXhdpi, "config.xhdpi.apk");
                var mf = z.CreateEntry("manifest.json");
                using var ms = new StreamWriter(mf.Open());
                ms.Write("""{"package_name":"org.war.rich","split_apks":[{"file":"base.apk"},{"file":"config.missing_pack.apk"}]}""");
            }
            var (mfMissPkg, _) = SplitBundleHandler.PrepareForInstall(manifestMissXapk, handler, logger);
            using (mfMissPkg)
            {
                TestRunner.AssertTrue(mfMissPkg is not null && mfMissPkg.IsIncomplete, "Missing manifest.json entry flagged incomplete");
                TestRunner.AssertTrue(mfMissPkg!.MissingRequiredSplits.Any(m => m.Contains("config.missing_pack.apk", StringComparison.OrdinalIgnoreCase)),
                    "Missing filename from manifest.json reported");
            }
            Console.WriteLine("  OK: Incomplete bundle detection (base/density/language/manifest.json)");

            // 16. Bare split part opened directly without base.apk
            var orphanDir = Path.Combine(tempDir, "orphan-split");
            Directory.CreateDirectory(orphanDir);
            var orphanPath = Path.Combine(orphanDir, "split_config.arm64_v8a.apk");
            File.Copy(rArm64, orphanPath);
            var (orphanPkg, orphanErr) = SplitBundleHandler.PrepareForInstall(orphanPath, handler, logger);
            TestRunner.AssertTrue(orphanPkg is null && orphanErr!.Contains("base.apk", StringComparison.OrdinalIgnoreCase),
                $"Expected missing base.apk message for orphan split, got: {orphanErr}");
            Console.WriteLine("  OK: Orphan split APK part rejected with missing base.apk message");

            // 17. Bundle extraction cancellation cleans up cleanly
            using (var cancelExtract = new CancellationTokenSource())
            {
                cancelExtract.Cancel();
                bool threwCancel = false;
                try
                {
                    SplitBundleHandler.PrepareForInstall(richXapk, handler, logger, cancellationToken: cancelExtract.Token);
                }
                catch (OperationCanceledException)
                {
                    threwCancel = true;
                }
                TestRunner.AssertTrue(threwCancel, "Cancelled extraction threw OperationCanceledException");
            }
            Console.WriteLine("  OK: Bundle extraction cancellation handled safely");

            // 18. FileAssociationManager covers .apk, .xapk, .apks, .apkm
            var exts = FileAssociationManager.SupportedAssociations.Select(a => a.Extension).ToHashSet(StringComparer.OrdinalIgnoreCase);
            TestRunner.AssertTrue(exts.Contains(".apk") && exts.Contains(".xapk") && exts.Contains(".apks") && exts.Contains(".apkm"),
                "All Android package extensions registered in FileAssociationManager");
            Console.WriteLine("  OK: FileAssociationManager covers .apk, .xapk, .apks, .apkm");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    internal static void WriteSyntheticApk(
        string outputPath,
        string packageName,
        string appLabel,
        string versionName,
        int versionCode,
        int minSdk,
        int targetSdk,
        string activityName,
        string[] abis,
        string[] permissions,
        bool debuggable,
        (string Name, byte[] Data)[]? extraEntries = null,
        string? splitName = null,
        string? requiredSplitTypes = null)
    {
        if (File.Exists(outputPath)) File.Delete(outputPath);
        var manifest = BuildBinaryAxmlManifest(packageName, appLabel, versionName, versionCode, minSdk, targetSdk, activityName, permissions, debuggable, splitName, requiredSplitTypes);

        using var archive = ZipFile.Open(outputPath, ZipArchiveMode.Create);
        var mEntry = archive.CreateEntry("AndroidManifest.xml");
        using (var ms = mEntry.Open()) ms.Write(manifest);

        foreach (var abi in abis)
        {
            var lib = archive.CreateEntry($"lib/{abi}/libnative.so");
            using var ls = lib.Open();
            ls.Write([0x7F, (byte)'E', (byte)'L', (byte)'F']);
        }

        if (extraEntries is not null)
        {
            foreach (var (name, data) in extraEntries)
            {
                var e = archive.CreateEntry(name);
                using var s = e.Open();
                s.Write(data);
            }
        }
    }

    private static byte[] BuildBinaryAxmlManifest(
        string packageName,
        string appLabel,
        string versionName,
        int versionCode,
        int minSdk,
        int targetSdk,
        string activityName,
        string[] permissions,
        bool debuggable,
        string? splitName = null,
        string? requiredSplitTypes = null)
    {
        var pool = new List<string>();
        int Str(string s)
        {
            var idx = pool.IndexOf(s);
            if (idx >= 0) return idx;
            pool.Add(s);
            return pool.Count - 1;
        }

        // Pre-build body chunks using string pool indices.
        var body = new MemoryStream();
        void StartElem(string tag, params (string Name, byte Type, int DataOrStrIdx, int RawIdx)[] attrs)
        {
            var tagIdx = Str(tag);
            var attrBytes = new byte[attrs.Length * 20];
            for (int i = 0; i < attrs.Length; ++i)
            {
                var nameIdx = Str(attrs[i].Name);
                int off = i * 20;
                BinaryPrimitives.WriteUInt32LittleEndian(attrBytes.AsSpan(off + 0), 0xFFFFFFFFu); // ns
                BinaryPrimitives.WriteUInt32LittleEndian(attrBytes.AsSpan(off + 4), (uint)nameIdx);
                BinaryPrimitives.WriteUInt32LittleEndian(attrBytes.AsSpan(off + 8), attrs[i].RawIdx >= 0 ? (uint)attrs[i].RawIdx : 0xFFFFFFFFu);
                BinaryPrimitives.WriteUInt16LittleEndian(attrBytes.AsSpan(off + 12), 8); // value size
                attrBytes[off + 14] = 0;
                attrBytes[off + 15] = attrs[i].Type;
                BinaryPrimitives.WriteInt32LittleEndian(attrBytes.AsSpan(off + 16), attrs[i].DataOrStrIdx);
            }

            Span<byte> hdr = stackalloc byte[36];
            BinaryPrimitives.WriteUInt16LittleEndian(hdr[0..], 0x0102); // RES_XML_START_ELEMENT_TYPE
            BinaryPrimitives.WriteUInt16LittleEndian(hdr[2..], 16);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..], (uint)(36 + attrBytes.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[8..], 1); // line
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[12..], 0xFFFFFFFFu); // comment
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[16..], 0xFFFFFFFFu); // ns
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[20..], (uint)tagIdx);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr[24..], 20); // attrStart
            BinaryPrimitives.WriteUInt16LittleEndian(hdr[26..], 20); // attrSize
            BinaryPrimitives.WriteUInt16LittleEndian(hdr[28..], (ushort)attrs.Length);
            body.Write(hdr);
            body.Write(attrBytes);
        }

        void EndElem(string tag)
        {
            var tagIdx = Str(tag);
            Span<byte> hdr = stackalloc byte[24];
            BinaryPrimitives.WriteUInt16LittleEndian(hdr[0..], 0x0103); // RES_XML_END_ELEMENT_TYPE
            BinaryPrimitives.WriteUInt16LittleEndian(hdr[2..], 16);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..], 24);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[8..], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[12..], 0xFFFFFFFFu);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[16..], 0xFFFFFFFFu);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[20..], (uint)tagIdx);
            body.Write(hdr);
        }

        int pkgIdx = Str(packageName);
        int verNameIdx = Str(versionName);
        int labelIdx = Str(appLabel);
        int actIdx = Str(activityName);

        var manifestAttrs = new List<(string Name, byte Type, int DataOrStrIdx, int RawIdx)>
        {
            ("package", 0x03, pkgIdx, pkgIdx),
            ("versionName", 0x03, verNameIdx, verNameIdx),
            ("versionCode", 0x10, versionCode, -1)
        };
        if (!string.IsNullOrEmpty(splitName))
        {
            int sIdx = Str(splitName);
            manifestAttrs.Add(("split", 0x03, sIdx, sIdx));
        }
        if (!string.IsNullOrEmpty(requiredSplitTypes))
        {
            int rIdx = Str(requiredSplitTypes);
            manifestAttrs.Add(("requiredSplitTypes", 0x03, rIdx, rIdx));
        }
        StartElem("manifest", manifestAttrs.ToArray());

        StartElem("uses-sdk",
            ("minSdkVersion", 0x10, minSdk, -1),
            ("targetSdkVersion", 0x10, targetSdk, -1));
        EndElem("uses-sdk");

        foreach (var p in permissions)
        {
            int pIdx = Str(p);
            StartElem("uses-permission", ("name", 0x03, pIdx, pIdx));
            EndElem("uses-permission");
        }

        StartElem("application",
            ("label", 0x03, labelIdx, labelIdx),
            ("debuggable", 0x12, debuggable ? -1 : 0, -1));

        StartElem("activity", ("name", 0x03, actIdx, actIdx));
        StartElem("intent-filter");
        int mainIdx = Str("android.intent.action.MAIN");
        StartElem("action", ("name", 0x03, mainIdx, mainIdx));
        EndElem("action");
        int launcherIdx = Str("android.intent.category.LAUNCHER");
        StartElem("category", ("name", 0x03, launcherIdx, launcherIdx));
        EndElem("category");
        EndElem("intent-filter");
        EndElem("activity");

        EndElem("application");
        EndElem("manifest");

        var stringPoolChunk = BuildUtf8StringPool(pool);
        var bodyBytes = body.ToArray();
        var totalSize = 8 + stringPoolChunk.Length + bodyBytes.Length;

        var full = new byte[totalSize];
        BinaryPrimitives.WriteUInt16LittleEndian(full.AsSpan(0), 0x0003); // RES_XML_TYPE
        BinaryPrimitives.WriteUInt16LittleEndian(full.AsSpan(2), 8);
        BinaryPrimitives.WriteUInt32LittleEndian(full.AsSpan(4), (uint)totalSize);
        stringPoolChunk.CopyTo(full.AsSpan(8));
        bodyBytes.CopyTo(full.AsSpan(8 + stringPoolChunk.Length));
        return full;
    }

    private static byte[] BuildUtf8StringPool(List<string> strings)
    {
        var offsets = new int[strings.Count];
        var strData = new MemoryStream();
        for (int i = 0; i < strings.Count; ++i)
        {
            offsets[i] = (int)strData.Position;
            var utf8 = Encoding.UTF8.GetBytes(strings[i]);
            strData.WriteByte((byte)strings[i].Length);
            strData.WriteByte((byte)utf8.Length);
            strData.Write(utf8);
            strData.WriteByte(0);
        }
        while (strData.Position % 4 != 0) strData.WriteByte(0);

        var dataBytes = strData.ToArray();
        var stringsStart = 28 + strings.Count * 4;
        var chunkSize = stringsStart + dataBytes.Length;
        var buf = new byte[chunkSize];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0), 0x0001); // RES_STRING_POOL_TYPE
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2), 28);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), (uint)chunkSize);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), (uint)strings.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12), 0); // styleCount
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16), 1u << 8); // UTF8_FLAG
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20), (uint)stringsStart);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24), 0);
        for (int i = 0; i < offsets.Length; ++i)
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28 + i * 4), (uint)offsets[i]);
        dataBytes.CopyTo(buf.AsSpan(stringsStart));
        return buf;
    }
}
