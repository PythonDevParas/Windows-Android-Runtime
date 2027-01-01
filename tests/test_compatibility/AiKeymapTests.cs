using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json;
using WAR.Core;

namespace WAR.Tests.Compatibility;

internal static class AiKeymapTests
{
    public static async Task RunAllAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "war-aikeymap-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        using var logger = new Logger(Path.Combine(tempDir, "logs"));

        try
        {
            // 1. DPAPI encryption round-trip (plaintext never stored in ciphertext)
            const string dummySecret = "war_test_dummy_secret_value_1234";
            var enc = AiKeymapManager.ProtectApiKey(dummySecret);
            TestRunner.AssertTrue(!string.IsNullOrWhiteSpace(enc) && !enc!.Contains(dummySecret, StringComparison.Ordinal),
                "DPAPI encrypted API key does not contain plaintext");
            TestRunner.AssertEqual(dummySecret, AiKeymapManager.UnprotectApiKey(enc), "DPAPI decrypt round-trip matches");
            Console.WriteLine("  OK: Windows DPAPI API key protection round-trip");

            // 2. Endpoint URL validation
            TestRunner.AssertTrue(AiKeymapManager.IsTrustedEndpointUrl("https://api.example.com/v1/chat/completions"), "HTTPS allowed");
            TestRunner.AssertTrue(AiKeymapManager.IsTrustedEndpointUrl("http://127.0.0.1:11434/v1/chat/completions"), "Loopback HTTP allowed");
            TestRunner.AssertTrue(AiKeymapManager.IsTrustedEndpointUrl("http://localhost:1234/v1/chat/completions"), "localhost HTTP allowed");
            TestRunner.AssertTrue(!AiKeymapManager.IsTrustedEndpointUrl("http://remote.example.com/v1/chat/completions"), "Remote HTTP rejected");
            TestRunner.AssertTrue(!AiKeymapManager.IsTrustedEndpointUrl("file:///C:/secret.txt"), "file:// rejected");
            Console.WriteLine("  OK: AI endpoint URL security allowlist");

            // 3. Pure-C# PNG encoder produces valid PNG header + IHDR + IEND
            var bgra = new byte[4 * 2 * 4];
            for (int i = 0; i < bgra.Length; i += 4)
            {
                bgra[i] = 0x10; bgra[i + 1] = 0x80; bgra[i + 2] = 0xF0; bgra[i + 3] = 0xFF;
            }
            var png = AiKeymapManager.EncodePngFromBgra(bgra, 4, 2);
            TestRunner.AssertTrue(png.Length > 40 &&
                                  png[0] == 0x89 && png[1] == 0x50 && png[2] == 0x4E && png[3] == 0x47,
                "PNG signature valid");
            TestRunner.AssertEqual(4u, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16, 4)), "PNG width");
            TestRunner.AssertEqual(2u, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20, 4)), "PNG height");
            Console.WriteLine("  OK: Pure-C# BGRA -> PNG encoder");

            // 4. Strict response validator (JSON fences, plain lines, disallowed keys & bad coords rejected)
            var parsed = AiKeymapManager.ParseAndValidateKeymapResponse(
                """
                ```json
                {
                  "bindings": [
                    "stick 51 29 47 32 0.15 0.75 0.11",
                    "tap 62 0.90 0.78",
                    "tap 131 0.50 0.50",
                    "tap 3 0.20 0.20",
                    "tap 4 0.20 0.20",
                    "tap 62 0.50 0.50",
                    "tap 46 1.50 0.50",
                    "swipe 45 0.80 0.60 0.40 0.60",
                    "rm -rf /",
                    "key 38 66"
                  ]
                }
                ```
                """);
            TestRunner.AssertEqual(4, parsed.Count, $"Expected 4 valid bindings, got {parsed.Count}: {string.Join(" | ", parsed)}");
            TestRunner.AssertTrue(parsed[0].StartsWith("stick 51 29 47 32 "), "WASD stick preserved");
            TestRunner.AssertTrue(parsed[1].StartsWith("tap 62 "), "Space tap preserved");
            TestRunner.AssertTrue(parsed[2].StartsWith("swipe 45 "), "Swipe preserved");
            TestRunner.AssertTrue(parsed[3] == "key 38 66", "Key remap preserved");
            Console.WriteLine("  OK: AI binding validator (rejects Home/Back/F1, duplicates, bad coords, garbage)");

            // 5. Mock Vision-capable API end-to-end
            var dataDir = Path.Combine(tempDir, "storage");
            var existingKeymap = KeymapManager.ResolveKeymapFilePath(dataDir, "org.war.shooter")!;
            Directory.CreateDirectory(Path.GetDirectoryName(existingKeymap)!);
            File.WriteAllText(existingKeymap, "tap 62 0.1 0.1\n");

            bool sawImageUrl = false;
            using var visionClient = new HttpClient(new StubHandler(async req =>
            {
                var body = await req.Content!.ReadAsStringAsync();
                if (body.Contains("data:image/png;base64,", StringComparison.Ordinal)) sawImageUrl = true;
                var reply = JsonSerializer.Serialize(new
                {
                    choices = new[]
                    {
                        new { message = new { content = "{\"bindings\":[\"stick 51 29 47 32 0.14 0.72 0.11\",\"tap 62 0.88 0.76\"]}" } }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(reply, Encoding.UTF8, "application/json")
                };
            }));

            var cfg = new AiKeymapConfig
            {
                Endpoint = "https://mock.local/api/v1/chat/completions",
                Model = "mock-vision",
                ApiKeyProtectedBase64 = enc!,
                AllowTextFallback = true
            };
            var vRes = await AiKeymapManager.GenerateAndApplyAsync(
                "org.war.shooter", "Mock Shooter", dataDir, cfg, logger,
                screenshotPngOverride: png, screenWidth: 1280, screenHeight: 720, httpClientOverride: visionClient);
            TestRunner.AssertTrue(vRes.Success && vRes.UsedVision && !vRes.UsedTextFallback, "Vision mock succeeded");
            TestRunner.AssertTrue(sawImageUrl, "Vision request sent PNG data URI");
            TestRunner.AssertTrue(File.Exists(existingKeymap + ".bak"), "Previous keymap backed up to .bak");
            var writtenVision = File.ReadAllText(existingKeymap);
            TestRunner.AssertTrue(writtenVision.Contains("WAR AI Vision keymap") && writtenVision.Contains("tap 62 0.88 0.76"),
                "Vision keymap written cleanly");
            Console.WriteLine("  OK: Vision-capable mock API end-to-end + backup");

            // 6. Mock text-only API (imitating cognixx.ai.studio HTTP 400 rejection of image_url)
            int callCount = 0;
            using var textOnlyClient = new HttpClient(new StubHandler(async req =>
            {
                callCount++;
                var body = await req.Content!.ReadAsStringAsync();
                if (body.Contains("image_url", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent(
                            "{\"error\":{\"message\":\"A non-empty \\\"messages\\\" array or \\\"prompt\\\" string is required.\",\"type\":\"invalid_request_error\"}}",
                            Encoding.UTF8, "application/json")
                    };
                }
                var reply = JsonSerializer.Serialize(new
                {
                    choices = new[]
                    {
                        new { message = new { content = "{\"bindings\":[\"stick 51 29 47 32 0.15 0.74 0.12\",\"tap 62 0.89 0.78\"]}" } }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(reply, Encoding.UTF8, "application/json")
                };
            }));

            var textCfg = new AiKeymapConfig
            {
                Endpoint = cfg.Endpoint,
                Model = "Cognixx-flash",
                ApiKeyProtectedBase64 = cfg.ApiKeyProtectedBase64,
                AllowTextFallback = true
            };
            var tRes = await AiKeymapManager.GenerateAndApplyAsync(
                "org.war.shooter", "Mock Shooter", dataDir, textCfg, logger,
                screenshotPngOverride: png, screenWidth: 1280, screenHeight: 720, httpClientOverride: textOnlyClient);
            TestRunner.AssertTrue(tRes.Success && !tRes.UsedVision && tRes.UsedTextFallback && callCount == 2,
                "Text-only fallback triggered honestly");
            TestRunner.AssertTrue(tRes.Message.Contains("TEXT-ONLY", StringComparison.OrdinalIgnoreCase) &&
                                  tRes.Message.Contains("did NOT see the screenshot", StringComparison.OrdinalIgnoreCase),
                "User clearly informed API did not read screenshot");
            TestRunner.AssertTrue(File.ReadAllText(existingKeymap).Contains("text-only DRAFT", StringComparison.OrdinalIgnoreCase),
                "Keymap header marks text-only draft");

            // With fallback disabled, fails honestly instead of guessing
            cfg.AllowTextFallback = false;
            var denyRes = await AiKeymapManager.GenerateAndApplyAsync(
                "org.war.shooter", "Mock Shooter", dataDir, cfg, logger,
                screenshotPngOverride: png, screenWidth: 1280, screenHeight: 720, httpClientOverride: textOnlyClient);
            TestRunner.AssertTrue(!denyRes.Success && denyRes.Message.Contains("text-only", StringComparison.OrdinalIgnoreCase),
                "Refuses text-only fallback when disabled");
            Console.WriteLine("  OK: Text-only API rejection detected honestly (draft fallback + deny mode)");

            // 7. KeymapManager fixes: LF line endings, duplicate key replacement, numeric-first Home/Back, gamepad target block
            var kmData = Path.Combine(tempDir, "km_storage");
            TestRunner.AssertTrue(!KeymapManager.TryParseKeyCode("3", out _), "Numeric 3 (Home) blocked");
            TestRunner.AssertTrue(!KeymapManager.TryParseKeyCode("4", out _), "Numeric 4 (Back) blocked");
            TestRunner.AssertTrue(KeymapManager.TryParseKeyCode("DIGIT3", out int d3) && d3 == 10, "DIGIT3 maps to KEYCODE_3 (10)");
            TestRunner.AssertTrue(KeymapManager.TryParseKeyCode("PAD_A", out int pa) && pa == 800, "PAD_A maps to 800");
            TestRunner.AssertTrue(!KeymapManager.TryParseTargetKeyCode("805", out _), "key target rejects gamepad range 800..820");
            var r1 = KeymapManager.AppendBinding(kmData, "org.war.game", "tap 62 0.2 0.2");
            var r2 = KeymapManager.AppendBinding(kmData, "org.war.game", "tap 62 0.8 0.9");
            var rBad = KeymapManager.AppendBinding(kmData, "org.war.game", "key 38 805");
            TestRunner.AssertTrue(r1.Success && r2.Success && !rBad.Success, "AppendBinding replaces cleanly and rejects bad key target");
            var kmPath = KeymapManager.ResolveKeymapFilePath(kmData, "org.war.game")!;
            var kmRaw = File.ReadAllText(kmPath);
            TestRunner.AssertTrue(!kmRaw.Contains('\r') && kmRaw.Contains("tap 62 0.8 0.9") && !kmRaw.Contains("0.2 0.2"),
                "Keymap uses Unix LF and replaces shadowed duplicate key");

            // 8. ResolveTargetPackageName prefers newer .ram (active app) over older .txt (install time)
            var sysApps = Path.Combine(kmData, "data", "system", "apps");
            Directory.CreateDirectory(sysApps);
            var oldTxt = Path.Combine(sysApps, "data-app-org.war.newerinstall.apk.txt");
            var activeRam = Path.Combine(sysApps, "data-app-org.war.activegame.apk.ram");
            File.WriteAllText(oldTxt, "2 0\norg.war.newerinstall\nNewer\n.Main\n1.0\n");
            File.SetLastWriteTimeUtc(oldTxt, DateTime.UtcNow.AddMinutes(-10));
            File.WriteAllText(activeRam, "ram");
            File.SetLastWriteTimeUtc(activeRam, DateTime.UtcNow);
            TestRunner.AssertEqual("org.war.activegame", AiKeymapManager.ResolveTargetPackageName(null, kmData),
                "ResolveTargetPackageName picks most recently active .ram app");
            Console.WriteLine("  OK: KeymapManager LF/dedup/reserved/target validation & active .ram package detection");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request);
    }
}
