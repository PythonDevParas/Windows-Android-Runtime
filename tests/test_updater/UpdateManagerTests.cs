using WAR.Core;

namespace WAR.Tests.Updater;

internal static class UpdateManagerTests
{
    public static Task RunAllAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "war-updater-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            const string sampleHtml = """
                <!DOCTYPE html>
                <html><body>
                <script type="application/json" id="war-updates">
                {
                  "project": "Win-Android Runtime (WAR)",
                  "latest": "1.0.5",
                  "releases": [
                    {
                      "version": "1.0.5",
                      "tag": "v1.0.5",
                      "title": "WAR 1.0.5",
                      "released_at": "2027-01-10",
                      "zip_url": "https://github.com/PythonDevParas/Windows-Android-Runtime/releases/download/v1.0.5/WAR-1.0.5-win-x64.zip",
                      "zip_sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                      "notes": "Test update"
                    },
                    {
                      "version": "1.0.0",
                      "tag": "v1.0.0",
                      "title": "WAR 1.0.0",
                      "released_at": "2026-12-31",
                      "zip_url": "https://github.com/PythonDevParas/Windows-Android-Runtime/releases/download/v1.0.0/WAR-1.0.0-win-x64.zip",
                      "zip_sha256": "",
                      "notes": "Old release"
                    }
                  ]
                }
                </script>
                </body></html>
                """;

            var manifest = UpdateManager.ParseManifestFromHtml(sampleHtml);
            TestRunner.AssertTrue(manifest is not null && manifest.Latest == "1.0.5" && manifest.Releases.Count == 2, "Parsed war-updates manifest from index.html");

            TestRunner.AssertTrue(UpdateManager.IsNewerVersion("1.0.5", "1.0.2"), "1.0.5 > 1.0.2");
            TestRunner.AssertTrue(!UpdateManager.IsNewerVersion("1.0.2", "1.0.2"), "1.0.2 not newer than 1.0.2");
            TestRunner.AssertTrue(!UpdateManager.IsNewerVersion("1.0.0", "1.0.2"), "1.0.0 not newer than 1.0.2");

            TestRunner.AssertTrue(UpdateManager.IsTrustedReleaseZipUrl("https://github.com/PythonDevParas/Windows-Android-Runtime/releases/download/v1.0.5/WAR.zip"), "GitHub HTTPS allowed");
            TestRunner.AssertTrue(!UpdateManager.IsTrustedReleaseZipUrl("http://github.com/a/b.zip"), "HTTP rejected");
            TestRunner.AssertTrue(!UpdateManager.IsTrustedReleaseZipUrl("https://evil.example/war.zip"), "Untrusted host rejected");

            // Test real repo index.html parses cleanly
            var repoIndex = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "index.html"));
            if (File.Exists(repoIndex))
            {
                var repoManifest = UpdateManager.ParseManifestFromHtml(File.ReadAllText(repoIndex));
                TestRunner.AssertTrue(repoManifest is not null && repoManifest.Latest == DiagnosticsEngine.WarVersion, "Repo index.html manifest valid & matches WAR version");
            }

            // Generate update.bat and verify it preserves installed apps & checks SHA-256
            var batPath = UpdateManager.GenerateUpdateBatchFile(
                manifest!.Releases[0],
                Path.Combine(tempDir, "WAR Install"),
                Path.Combine(tempDir, ".war.update"));
            TestRunner.AssertTrue(File.Exists(batPath) && Path.GetFileName(batPath) == "update.bat", "update.bat created");
            var bat = File.ReadAllText(batPath);
            TestRunner.AssertTrue(bat.Contains("robocopy") && bat.Contains("/E") && bat.Contains("/XD \"storage\""), "update.bat preserves Android.engine\\storage via /E /XD");
            TestRunner.AssertTrue(!bat.Contains("/MIR"), "update.bat must never use destructive /MIR");
            TestRunner.AssertTrue(bat.Contains("Get-FileHash") && bat.Contains("0123456789ABCDEF"), "update.bat verifies SHA-256");

            Console.WriteLine("  OK: index.html manifest parsing, SemVer comparison, HTTPS allowlist, and safe update.bat generation");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        return Task.CompletedTask;
    }
}
