using System.Text;
using WAR.Core;

namespace WAR.Tests.Wnr;

internal static class WnrTests
{
    public static Task RunAllAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "war-wnr-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        using var logger = new Logger(Path.Combine(tempDir, "logs"));

        try
        {
            // 1. Live native C++20 WNR hardware, firmware, storage, network, and audio probe
            var hw = NativeRuntimeManager.AssessHardware();
            TestRunner.AssertEqual(DiagnosticsEngine.WarVersion, hw.WarVersion, "WNR version matches WAR version");
            TestRunner.AssertTrue(hw.Experimental, "WNR labeled experimental");
            TestRunner.AssertTrue(!hw.BundledOsIncluded, "No third-party OS bundled");
            TestRunner.AssertTrue(!hw.ModifiesPartitionsAutomatically, "Never modifies partitions automatically");
            TestRunner.AssertTrue(!hw.SpoofsHardwareIdentity, "Never spoofs hardware identity");
            TestRunner.AssertTrue(hw.HostProbeVerified && !hw.BootTestedOnPhysicalHardware, "Honest physical-boot status flags");
            TestRunner.AssertTrue(!string.IsNullOrWhiteSpace(hw.CpuBrand) && hw.LogicalCpus > 0 && hw.TotalRamGb > 0, "Real CPU/RAM probed");
            TestRunner.AssertTrue(hw.FixedVolumes.Count > 0, "At least one fixed storage volume detected");
            TestRunner.AssertTrue(hw.FirmwareMode is "UEFI" or "BIOS" or "Unknown", $"Valid firmware mode ({hw.FirmwareMode})");
            TestRunner.AssertTrue(hw.RecommendedOsId is "bliss-os" or "android-x86" or "none", $"Valid OS recommendation ({hw.RecommendedOsId})");
            Console.WriteLine($"  OK: Live WNR probe ({hw.CpuBrand}, x86_64-v2={hw.SupportsX86_64V2}, {hw.FirmwareMode}, {hw.TotalRamGb:0.0}GB, gpus={hw.GpuAdapters.Count}, fixed={hw.FixedVolumes.Count}, nics={hw.NetworkAdapters.Count}, audio={hw.AudioDevices.Count}, rec={hw.RecommendedOsId})");

            // 2. OS comparison catalog verification
            var catalog = NativeRuntimeManager.GetOsCatalog();
            TestRunner.AssertTrue(catalog.Count >= 5, "OS catalog compares major candidates");
            var bliss = catalog.FirstOrDefault(c => c.Id == "bliss-os");
            var ax86 = catalog.FirstOrDefault(c => c.Id == "android-x86");
            TestRunner.AssertTrue(bliss is not null && bliss.Recommended && bliss.License.Contains("GPL v3", StringComparison.OrdinalIgnoreCase),
                "Bliss OS catalog entry includes dual GPLv3 notice");
            TestRunner.AssertTrue(ax86 is not null && ax86.Status.Contains("Dormant", StringComparison.OrdinalIgnoreCase),
                "Android-x86 entry notes dormant status honestly");
            Console.WriteLine("  OK: OS catalog comparison and licensing disclosures verified");

            // 3. Real native C++20 ISO9660 + El Torito + BCrypt SHA-256 verification
            var isoPath = Path.Combine(tempDir, "test-android-x86.iso");
            var isoBytes = new byte[0xA000]; // 40 KiB synthetic ISO
            // Sector 16 (0x8000): ISO 9660 Primary Volume Descriptor
            isoBytes[0x8000] = 0x01;
            Encoding.ASCII.GetBytes("CD001").CopyTo(isoBytes, 0x8001);
            Encoding.ASCII.GetBytes("WAR_TEST_ISO_VOL").CopyTo(isoBytes, 0x8000 + 40);
            // Sector 17 (0x8800): El Torito Boot Record Volume Descriptor
            isoBytes[0x8800] = 0x00;
            Encoding.ASCII.GetBytes("CD001").CopyTo(isoBytes, 0x8801);
            Encoding.ASCII.GetBytes("EL TORITO SPECIFICATION").CopyTo(isoBytes, 0x8807);
            File.WriteAllBytes(isoPath, isoBytes);

            var okIso = NativeRuntimeManager.VerifyIsoImage(isoPath);
            TestRunner.AssertTrue(okIso.Valid && okIso.IsIso9660 && okIso.IsBootableElTorito, "Synthetic ISO9660 + El Torito verified");
            TestRunner.AssertEqual("WAR_TEST_ISO_VOL", okIso.VolumeId, "ISO Volume ID extracted");
            TestRunner.AssertTrue(okIso.Sha256Hex.Length == 64, "SHA-256 computed");

            var matchIso = NativeRuntimeManager.VerifyIsoImage(isoPath, okIso.Sha256Hex.ToUpperInvariant());
            TestRunner.AssertTrue(matchIso.Valid && matchIso.Sha256MatchStatus == "MATCHED", "Case-insensitive expected SHA-256 matched");

            var badHashIso = NativeRuntimeManager.VerifyIsoImage(isoPath, new string('0', 64));
            TestRunner.AssertTrue(!badHashIso.Valid && badHashIso.Sha256MatchStatus == "MISMATCH", "Wrong SHA-256 rejected");

            var bogusPath = Path.Combine(tempDir, "not-an-iso.iso");
            File.WriteAllBytes(bogusPath, Encoding.ASCII.GetBytes("definitely not an ISO image"));
            var bogusIso = NativeRuntimeManager.VerifyIsoImage(bogusPath);
            TestRunner.AssertTrue(!bogusIso.Valid && !bogusIso.IsIso9660, "Bogus non-ISO rejected");
            Console.WriteLine("  OK: Native ISO9660 + El Torito + BCrypt SHA-256 verifier");

            // 4. WNR diagnostic report generation + honest NOT TESTED markers
            var diag = NativeRuntimeManager.GenerateDiagnosticReport(logger, isoPath, okIso.Sha256Hex, Path.Combine(tempDir, "diag"));
            TestRunner.AssertTrue(File.Exists(diag.JsonPath) && File.Exists(diag.TextPath), "WNR JSON + TXT diagnostic reports created");
            var txt = File.ReadAllText(diag.TextPath);
            TestRunner.AssertTrue(txt.Contains("Paras Tech Industries") && txt.Contains("NOT TESTED"),
                "WNR report includes developer attribution and honest NOT TESTED physical-boot status");
            Console.WriteLine("  OK: WNR diagnostic report generation");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        return Task.CompletedTask;
    }
}
