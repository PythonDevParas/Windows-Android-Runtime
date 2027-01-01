using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using WAR.Core.Models;

namespace WAR.Core;

public sealed class AiKeymapConfig
{
    public string Endpoint { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string ApiKeyProtectedBase64 { get; set; } = string.Empty;
    public bool AllowTextFallback { get; set; } = true;
    public bool HotkeyEnabled { get; set; } = true;
    public int RequestTimeoutSeconds { get; set; } = 45;
}

public sealed record CapturedWindowPng(
    bool Success,
    byte[] PngBytes,
    int Width,
    int Height,
    string? ErrorMessage);

public sealed record AiKeymapResult(
    bool Success,
    bool UsedVision,
    bool UsedTextFallback,
    string? PackageName,
    string? KeymapPath,
    IReadOnlyList<string> AppliedBindings,
    string Message,
    string? DiagnosticDetail = null);

/// <summary>
/// Press F1 inside a running Tinydroid game to capture a screenshot of the game
/// viewport, ask a configured OpenAI-compatible AI endpoint for Tinydroid key
/// bindings (core/src/keymap.rs format), strictly validate every coordinate and
/// keycode, and save /data/system/keys/&lt;package&gt;.
///
/// Security:
/// - No API keys are hardcoded in source code or committed to git.
/// - Stored strictly per-user at %LOCALAPPDATA%\WAR\ai_keymap.json with Windows
///   DPAPI encryption (CryptProtectData, current-user scope).
/// - Never logs or echoes API keys.
/// - Never fakes vision: if an endpoint is text-only (rejects image_url), reports
///   it honestly and marks any text-only fallback as a draft.
/// </summary>
public static class AiKeymapManager
{
    private const int MaxScreenshotSide = 1024;
    private const int MaxBindings = 24;
    private const uint CryptProtectUiForbidden = 0x01;
    private const uint PwRenderFullContent = 0x00000002;
    private const uint Srccopy = 0x00CC0020;
    private const int Halftone = 4;

    private static readonly Regex SafePackageRegex =
        new(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$", RegexOptions.Compiled);

    private static readonly HashSet<int> DisallowedAiKeyCodes = [3, 4, 131, 820]; // Home, Back, F1 hotkey, pad cancel

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    #region Win32 DPAPI & Screenshot P/Invoke

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint CbData;
        public IntPtr PbData;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint BiSize;
        public int BiWidth;
        public int BiHeight;
        public ushort BiPlanes;
        public ushort BiBitCount;
        public uint BiCompression;
        public uint BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public uint BiClrUsed;
        public uint BiClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader BmiHeader;
        public uint BmiColors;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref PointStruct lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int w, int h, IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint cLines, [Out] byte[] lpvBits, ref BitmapInfo lpbmi, uint usage);

    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(IntPtr hdc, int index);

    #endregion

    public static string GetConfigPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WAR",
            "ai_keymap.json");

    public static AiKeymapConfig LoadConfig(Logger? logger = null)
    {
        try
        {
            var path = GetConfigPath();
            if (!File.Exists(path)) return new AiKeymapConfig();
            return JsonSerializer.Deserialize<AiKeymapConfig>(File.ReadAllText(path)) ?? new AiKeymapConfig();
        }
        catch (Exception ex)
        {
            logger?.Warn("AiKeymap", $"Could not read ai_keymap.json: {ex.Message}");
            return new AiKeymapConfig();
        }
    }

    public static void SaveConfig(AiKeymapConfig config)
    {
        var path = GetConfigPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json, new UTF8Encoding(false));
    }

    public static string? ProtectApiKey(string? plaintextKey)
    {
        if (string.IsNullOrEmpty(plaintextKey)) return string.Empty;
        var bytes = Encoding.UTF8.GetBytes(plaintextKey);
        var inPtr = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, inPtr, bytes.Length);
            var inBlob = new DataBlob { CbData = (uint)bytes.Length, PbData = inPtr };
            if (!CryptProtectData(ref inBlob, "WAR.AiKeymap", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var outBlob))
                return null;
            try
            {
                var protectedBytes = new byte[outBlob.CbData];
                Marshal.Copy(outBlob.PbData, protectedBytes, 0, protectedBytes.Length);
                return Convert.ToBase64String(protectedBytes);
            }
            finally
            {
                LocalFree(outBlob.PbData);
            }
        }
        finally
        {
            Array.Clear(bytes, 0, bytes.Length);
            Marshal.FreeHGlobal(inPtr);
        }
    }

    public static string? UnprotectApiKey(string? protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64)) return null;
        byte[] enc;
        try { enc = Convert.FromBase64String(protectedBase64); }
        catch { return null; }

        var inPtr = Marshal.AllocHGlobal(enc.Length);
        try
        {
            Marshal.Copy(enc, 0, inPtr, enc.Length);
            var inBlob = new DataBlob { CbData = (uint)enc.Length, PbData = inPtr };
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var outBlob))
                return null;
            try
            {
                var plain = new byte[outBlob.CbData];
                Marshal.Copy(outBlob.PbData, plain, 0, plain.Length);
                try { return Encoding.UTF8.GetString(plain); }
                finally { Array.Clear(plain, 0, plain.Length); }
            }
            finally
            {
                LocalFree(outBlob.PbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
        }
    }

    public static bool IsTrustedEndpointUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return true;
        if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            (uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
             uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    public static object GetRedactedConfigSummary(AiKeymapConfig cfg) => new
    {
        config_path = GetConfigPath(),
        endpoint = string.IsNullOrWhiteSpace(cfg.Endpoint) ? "(not set)" : cfg.Endpoint,
        model = string.IsNullOrWhiteSpace(cfg.Model) ? "(not set)" : cfg.Model,
        api_key_set = !string.IsNullOrWhiteSpace(cfg.ApiKeyProtectedBase64),
        api_key_storage = "Windows DPAPI (current-user encrypted, never committed or logged)",
        allow_text_fallback = cfg.AllowTextFallback,
        f1_hotkey_enabled = cfg.HotkeyEnabled,
        request_timeout_seconds = cfg.RequestTimeoutSeconds
    };

    public static string? ResolveTargetPackageName(string? explicitPackage, string? dataDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitPackage) && SafePackageRegex.IsMatch(explicitPackage))
            return explicitPackage;

        // Fall back to the most recently active app recorded by Tinydroid
        // (.ram files update on launch/exit; .txt files are written on install).
        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            var sysApps = Path.Combine(dataDirectory, "data", "system", "apps");
            if (Directory.Exists(sysApps))
            {
                try
                {
                    var latestByActivity = Directory.EnumerateFiles(sysApps, "data-app-*", SearchOption.TopDirectoryOnly)
                        .Where(f => f.EndsWith(".ram", StringComparison.OrdinalIgnoreCase) ||
                                    f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                        .Select(f => (File: f, Time: File.GetLastWriteTimeUtc(f)))
                        .OrderByDescending(x => x.Time)
                        .Select(x => ResolvePackageFromMetadataFile(x.File))
                        .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) &&
                                             !string.Equals(p, "id.tinydroid.home", StringComparison.OrdinalIgnoreCase) &&
                                             !AppRegistry.IsHiddenBackgroundPackage(p));
                    if (!string.IsNullOrWhiteSpace(latestByActivity)) return latestByActivity;
                }
                catch
                {
                }
            }
        }
        return null;
    }

    private static string? ResolvePackageFromMetadataFile(string filePath)
    {
        if (filePath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
        {
            return AppRegistry.TryParseTinydroidMetadataFile(filePath)?.PackageName;
        }
        var name = Path.GetFileName(filePath);
        if (!name.StartsWith("data-app-", StringComparison.OrdinalIgnoreCase) ||
            !name.EndsWith(".ram", StringComparison.OrdinalIgnoreCase))
            return null;
        var stem = name["data-app-".Length..^".ram".Length];
        if (stem.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            stem = stem[..^".apk".Length];
        return SafePackageRegex.IsMatch(stem) ? stem : null;
    }

    public static CapturedWindowPng CaptureTinydroidWindowPng()
    {
        IntPtr hwnd = IntPtr.Zero;
        IntPtr fallback = IntPtr.Zero;
        while ((hwnd = FindWindowExW(IntPtr.Zero, hwnd, "Tinydroid", null)) != IntPtr.Zero)
        {
            if (IsWindowVisible(hwnd)) break;
            fallback = hwnd;
        }
        if (hwnd == IntPtr.Zero) hwnd = fallback;
        if (hwnd == IntPtr.Zero)
            return new CapturedWindowPng(false, [], 0, 0, "No running game window (Tinydroid) was found.");
        if (IsIconic(hwnd))
            return new CapturedWindowPng(false, [], 0, 0, "Restore the game window before pressing F1 so a screenshot can be captured.");

        if (!GetClientRect(hwnd, out var cr) || cr.Right <= 0 || cr.Bottom <= 0)
            return new CapturedWindowPng(false, [], 0, 0, "Could not read game window size.");

        // Match war-window.c bottom-bar exclusion (44 * dpi / 96 when windowed).
        const int GwlStyle = -16;
        const long WsCaption = 0x00C00000L;
        bool isFullscreen = (GetWindowLongPtrW(hwnd, GwlStyle).ToInt64() & WsCaption) == 0;
        int barH = 0;
        if (!isFullscreen)
        {
            uint dpi = 96;
            try { dpi = GetDpiForWindow(hwnd); } catch { }
            if (dpi < 48 || dpi > 480)
            {
                var tmpDc = GetDC(hwnd);
                if (tmpDc != IntPtr.Zero)
                {
                    dpi = (uint)Math.Max(48, GetDeviceCaps(tmpDc, 90 /* LOGPIXELSY */));
                    ReleaseDC(hwnd, tmpDc);
                }
            }
            barH = 44 * (int)dpi / 96;
        }

        int srcW = cr.Right;
        int srcH = Math.Max(1, cr.Bottom - (cr.Bottom > barH + 32 ? barH : 0));

        var pt = new PointStruct { X = 0, Y = 0 };
        ClientToScreen(hwnd, ref pt);

        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            return new CapturedWindowPng(false, [], 0, 0, "Could not acquire display device context.");

        IntPtr srcDc = IntPtr.Zero;
        IntPtr srcBmp = IntPtr.Zero;
        IntPtr dstDc = IntPtr.Zero;
        IntPtr dstBmp = IntPtr.Zero;
        try
        {
            srcDc = CreateCompatibleDC(screenDc);
            srcBmp = CreateCompatibleBitmap(screenDc, srcW, srcH);
            if (srcDc == IntPtr.Zero || srcBmp == IntPtr.Zero)
                return new CapturedWindowPng(false, [], 0, 0, "Could not allocate screenshot bitmap.");

            var oldSrc = SelectObject(srcDc, srcBmp);
            bool captured = BitBlt(srcDc, 0, 0, srcW, srcH, screenDc, pt.X, pt.Y, Srccopy);
            if (!captured)
            {
                captured = PrintWindow(hwnd, srcDc, PwRenderFullContent);
            }
            if (!captured)
            {
                SelectObject(srcDc, oldSrc);
                return new CapturedWindowPng(false, [], 0, 0, "Failed to capture screenshot from game window.");
            }

            double scale = Math.Min(1.0, (double)MaxScreenshotSide / Math.Max(srcW, srcH));
            int dstW = Math.Max(1, (int)Math.Round(srcW * scale));
            int dstH = Math.Max(1, (int)Math.Round(srcH * scale));

            dstDc = CreateCompatibleDC(screenDc);
            dstBmp = CreateCompatibleBitmap(screenDc, dstW, dstH);
            if (dstDc == IntPtr.Zero || dstBmp == IntPtr.Zero)
            {
                SelectObject(srcDc, oldSrc);
                return new CapturedWindowPng(false, [], 0, 0, "Could not allocate resized screenshot bitmap.");
            }

            var oldDst = SelectObject(dstDc, dstBmp);
            SetStretchBltMode(dstDc, Halftone);
            StretchBlt(dstDc, 0, 0, dstW, dstH, srcDc, 0, 0, srcW, srcH, Srccopy);

            var bmi = new BitmapInfo
            {
                BmiHeader = new BitmapInfoHeader
                {
                    BiSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    BiWidth = dstW,
                    BiHeight = -dstH, // top-down
                    BiPlanes = 1,
                    BiBitCount = 32,
                    BiCompression = 0 // BI_RGB
                }
            };

            var bgra = new byte[dstW * dstH * 4];
            int lines = GetDIBits(dstDc, dstBmp, 0, (uint)dstH, bgra, ref bmi, 0 /* DIB_RGB_COLORS */);
            SelectObject(dstDc, oldDst);
            SelectObject(srcDc, oldSrc);

            if (lines <= 0)
                return new CapturedWindowPng(false, [], 0, 0, "GetDIBits failed to extract screenshot pixels.");

            var png = EncodePngFromBgra(bgra, dstW, dstH);
            return new CapturedWindowPng(true, png, dstW, dstH, null);
        }
        finally
        {
            if (dstBmp != IntPtr.Zero) DeleteObject(dstBmp);
            if (dstDc != IntPtr.Zero) DeleteDC(dstDc);
            if (srcBmp != IntPtr.Zero) DeleteObject(srcBmp);
            if (srcDc != IntPtr.Zero) DeleteDC(srcDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public static byte[] EncodePngFromBgra(byte[] bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            throw new ArgumentException("Invalid BGRA pixel buffer.");

        // Build PNG filtered scanlines (filter type 0 = None, RGB bytes only to shrink payload).
        int stride = 1 + width * 3;
        var raw = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            int dstRow = y * stride;
            raw[dstRow] = 0; // filter None
            int srcRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int si = srcRow + x * 4;
                int di = dstRow + 1 + x * 3;
                raw[di] = bgra[si + 2];     // R
                raw[di + 1] = bgra[si + 1]; // G
                raw[di + 2] = bgra[si];     // B
            }
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                z.Write(raw, 0, raw.Length);
            compressed = ms.ToArray();
        }

        using var outMs = new MemoryStream(compressed.Length + 64);
        outMs.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[0..4], (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..8], (uint)height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // truecolor RGB
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WritePngChunk(outMs, "IHDR"u8, ihdr);
        WritePngChunk(outMs, "IDAT"u8, compressed);
        WritePngChunk(outMs, "IEND"u8, []);
        return outMs.ToArray();
    }

    public static async Task<AiKeymapResult> GenerateAndApplyAsync(
        string packageName,
        string? appName,
        string? dataDirectory,
        AiKeymapConfig config,
        Logger logger,
        byte[]? screenshotPngOverride = null,
        int screenWidth = 1280,
        int screenHeight = 720,
        bool dryRun = false,
        HttpClient? httpClientOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (!SafePackageRegex.IsMatch(packageName))
        {
            return new AiKeymapResult(false, false, false, packageName, null, [],
                $"Invalid package name '{packageName}'.");
        }
        if (string.IsNullOrWhiteSpace(config.Endpoint) || !IsTrustedEndpointUrl(config.Endpoint))
        {
            return new AiKeymapResult(false, false, false, packageName, null, [],
                "AI keymap endpoint is missing or must use HTTPS (or http://127.0.0.1/localhost). Run 'WAR.exe --ai-keymap-config --endpoint <url> --model <model> --key-stdin'.");
        }
        if (string.IsNullOrWhiteSpace(config.Model))
        {
            return new AiKeymapResult(false, false, false, packageName, null, [],
                "AI model name is not configured. Run 'WAR.exe --ai-keymap-config --model <name>'.");
        }

        byte[] pngBytes;
        int w = screenWidth, h = screenHeight;
        if (screenshotPngOverride is not null)
        {
            pngBytes = screenshotPngOverride;
        }
        else
        {
            var shot = CaptureTinydroidWindowPng();
            if (!shot.Success)
                return new AiKeymapResult(false, false, false, packageName, null, [], shot.ErrorMessage ?? "Screenshot failed.");
            pngBytes = shot.PngBytes;
            w = shot.Width;
            h = shot.Height;
        }

        var apiKey = UnprotectApiKey(config.ApiKeyProtectedBase64);
        bool ownsClient = httpClientOverride is null;
        var client = httpClientOverride ?? new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(config.RequestTimeoutSeconds, 10, 120))
        };

        try
        {
            var visionPrompt = BuildVisionPrompt(packageName, appName, w, h);
            var b64 = Convert.ToBase64String(pngBytes);
            var visionPayload = JsonSerializer.Serialize(new
            {
                model = config.Model,
                messages = new object[]
                {
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "text", text = visionPrompt },
                            new { type = "image_url", image_url = new { url = $"data:image/png;base64,{b64}" } }
                        }
                    }
                },
                max_tokens = 600,
                temperature = 0.2
            });

            var (statusCode, body, err) = await PostChatCompletionAsync(client, config.Endpoint, apiKey, visionPayload, cancellationToken);
            bool usedVision = false;
            bool usedTextFallback = false;
            string? aiText = null;
            string? fallbackReason = null;

            if (err is null && statusCode is >= 200 and < 300)
            {
                aiText = ExtractAssistantText(body);
                usedVision = true;
            }
            else if (statusCode is 400 or 415 or 422 && LooksLikeTextOnlyRejection(body))
            {
                fallbackReason = $"Endpoint rejected image_url multimodal input (HTTP {statusCode}): this model/API appears to be text-only and did NOT read the screenshot.";
                logger.Warn("AiKeymap", fallbackReason);

                if (!config.AllowTextFallback)
                {
                    return new AiKeymapResult(false, false, false, packageName, null, [],
                        $"{fallbackReason} Configure a vision-capable OpenAI-compatible endpoint (e.g. OpenAI, Gemini, OpenRouter, or local Ollama vision model) for real screenshot-based key placement.",
                        body);
                }

                var textPrompt = BuildTextFallbackPrompt(packageName, appName, w, h);
                var textPayload = JsonSerializer.Serialize(new
                {
                    model = config.Model,
                    messages = new object[]
                    {
                        new { role = "user", content = textPrompt }
                    },
                    max_tokens = 600,
                    temperature = 0.2
                });

                var (tCode, tBody, tErr) = await PostChatCompletionAsync(client, config.Endpoint, apiKey, textPayload, cancellationToken, perRequestTimeoutSeconds: 20);
                if (tErr is not null || tCode < 200 || tCode >= 300)
                {
                    var modelHint = config.Endpoint.Contains("cognixx", StringComparison.OrdinalIgnoreCase) &&
                                    config.Model.Contains("pro", StringComparison.OrdinalIgnoreCase)
                        ? "\nTip: 'Cognixx-pro' frequently times out; try 'WAR.exe --ai-keymap-config --model cognixx-flash' for fast drafts, or use 'WAR.exe --keymap <pkg> --preset shooter|minecraft|wasd' / Ctrl+Shift+F9."
                        : "\nTip: Try 'WAR.exe --keymap <pkg> --preset shooter|minecraft|wasd' or press Ctrl+Shift+F9 in-game.";
                    return new AiKeymapResult(false, false, false, packageName, null, [],
                        $"{fallbackReason}\n\nText-only fallback also failed: {tErr ?? $"HTTP {tCode}"}{modelHint}",
                        tBody);
                }
                aiText = ExtractAssistantText(tBody);
                usedTextFallback = true;
            }
            else
            {
                var detail = err ?? $"HTTP {statusCode}: {TrimForDisplay(body, 280)}";
                logger.Warn("AiKeymap", $"AI request failed: {detail}");
                return new AiKeymapResult(false, false, false, packageName, null, [],
                    $"AI keymap request failed ({detail}).", body);
            }

            var bindings = ParseAndValidateKeymapResponse(aiText);
            if (bindings.Count == 0)
            {
                return new AiKeymapResult(false, usedVision, usedTextFallback, packageName, null, [],
                    "AI responded, but no valid Tinydroid keymap bindings could be parsed. Press Ctrl+Shift+F9 in-game to map keys manually.",
                    TrimForDisplay(aiText, 400));
            }

            string? targetPath = null;
            if (!dryRun)
            {
                targetPath = KeymapManager.ResolveKeymapFilePath(dataDirectory, packageName);
                if (targetPath is null)
                    return new AiKeymapResult(false, usedVision, usedTextFallback, packageName, null, bindings,
                        "Could not resolve Tinydroid keymap directory (Android.engine\\storage missing).");

                WriteKeymapAtomic(targetPath, packageName, config.Model, bindings, usedTextFallback);
            }

            var modeNote = usedVision
                ? $"AI Vision ({config.Model}) analyzed your screenshot and configured {bindings.Count} binding(s) for {appName ?? packageName}."
                : $"NOTICE: '{config.Model}' on this endpoint is TEXT-ONLY and did NOT see the screenshot!\n\n" +
                  $"WAR saved a {bindings.Count}-binding starting DRAFT based on the game name ({appName ?? packageName}). " +
                  "For true screenshot-based placement, configure a vision-capable model, or press Ctrl+Shift+F9 in-game to drag keys into place.";

            return new AiKeymapResult(true, usedVision, usedTextFallback, packageName, targetPath, bindings,
                $"{modeNote}\n\nRestart the app (or press Ctrl+Shift+F9) to load/fine-tune the keymap.",
                fallbackReason);
        }
        finally
        {
            if (ownsClient) client.Dispose();
        }
    }

    public static IReadOnlyList<string> ParseAndValidateKeymapResponse(string? rawResponse)
    {
        if (string.IsNullOrWhiteSpace(rawResponse)) return [];

        var candidateLines = new List<string>();
        var text = rawResponse.Trim();

        // 1. Try JSON {"bindings": [...]} (including inside ```json fences).
        var jsonStart = text.IndexOf('{');
        var jsonEnd = text.LastIndexOf('}');
        if (jsonStart >= 0 && jsonEnd > jsonStart)
        {
            try
            {
                using var doc = JsonDocument.Parse(text[jsonStart..(jsonEnd + 1)]);
                if (doc.RootElement.TryGetProperty("bindings", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()))
                            candidateLines.Add(el.GetString()!.Trim());
                    }
                }
            }
            catch
            {
                // Fall back to line scanning below.
            }
        }

        // 2. Always fall back to scanning plain lines (also strips code fences and bullet prefixes).
        if (candidateLines.Count == 0)
        {
            foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim().TrimStart('-', '*', '•').Trim();
                if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith('#')) continue;
                candidateLines.Add(line);
            }
        }

        var validated = new List<string>();
        var usedKeys = new HashSet<int>();

        foreach (var line in candidateLines)
        {
            if (validated.Count >= MaxBindings) break;
            var normalized = ValidateAndNormalizeBinding(line, usedKeys);
            if (normalized is not null) validated.Add(normalized);
        }
        return validated;
    }

    private static string? ValidateAndNormalizeBinding(string raw, HashSet<int> usedKeys)
    {
        var parts = raw.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;

        var verb = parts[0].ToLowerInvariant();
        if (verb == "tap" && parts.Length == 4)
        {
            if (!TryParseAiKey(parts[1], out int k) || !usedKeys.Add(k)) return null;
            if (!KeymapManager.TryParseCoord(parts[2], out double x) ||
                !KeymapManager.TryParseCoord(parts[3], out double y)) return null;
            return FormattableString.Invariant($"tap {k} {x:0.####} {y:0.####}");
        }
        if (verb == "swipe" && parts.Length == 6)
        {
            if (!TryParseAiKey(parts[1], out int k) || !usedKeys.Add(k)) return null;
            if (!KeymapManager.TryParseCoord(parts[2], out double x1) ||
                !KeymapManager.TryParseCoord(parts[3], out double y1) ||
                !KeymapManager.TryParseCoord(parts[4], out double x2) ||
                !KeymapManager.TryParseCoord(parts[5], out double y2)) return null;
            return FormattableString.Invariant($"swipe {k} {x1:0.####} {y1:0.####} {x2:0.####} {y2:0.####}");
        }
        if (verb == "stick" && parts.Length == 8)
        {
            if (!TryParseAiKey(parts[1], out int u) ||
                !TryParseAiKey(parts[2], out int l) ||
                !TryParseAiKey(parts[3], out int d) ||
                !TryParseAiKey(parts[4], out int r)) return null;
            if (!KeymapManager.TryParseCoord(parts[5], out double cx) ||
                !KeymapManager.TryParseCoord(parts[6], out double cy) ||
                !KeymapManager.TryParseCoord(parts[7], out double rad) ||
                rad is < 0.03 or > 0.35) return null;
            int[] stickKeys = [u, l, d, r];
            if (stickKeys.Distinct().Count() != 4 || stickKeys.Any(usedKeys.Contains)) return null;
            foreach (var sk in stickKeys) usedKeys.Add(sk);
            return FormattableString.Invariant($"stick {u} {l} {d} {r} {cx:0.####} {cy:0.####} {rad:0.####}");
        }
        if (verb == "key" && parts.Length == 3)
        {
            if (!TryParseAiKey(parts[1], out int from) ||
                !TryParseAiKey(parts[2], out int to) ||
                to is >= 800 and <= 820 || !usedKeys.Add(from)) return null;
            return $"key {from} {to}";
        }
        return null;
    }

    private static bool TryParseAiKey(string raw, out int keyCode)
    {
        keyCode = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        // Parse numeric Android keycodes FIRST so "3" (Home) and "4" (Back) are never
        // misinterpreted as digit key names ("3" -> KEYCODE_3 = 10) from KeyNameMap.
        if (int.TryParse(trimmed, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out keyCode))
        {
            return keyCode is >= 1 and < 1000 && !DisallowedAiKeyCodes.Contains(keyCode);
        }
        return KeymapManager.TryParseKeyCode(trimmed, out keyCode) && !DisallowedAiKeyCodes.Contains(keyCode);
    }

    private static void WriteKeymapAtomic(
        string targetPath,
        string packageName,
        string model,
        IReadOnlyList<string> bindings,
        bool isTextDraft)
    {
        var dir = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(dir);
        if (File.Exists(targetPath))
        {
            try { File.Copy(targetPath, targetPath + ".bak", overwrite: true); } catch { }
        }

        var lines = new List<string>
        {
            isTextDraft
                ? $"# WAR AI text-only DRAFT ({model}, screenshot NOT read) for {packageName} — press Ctrl+Shift+F9 to fine-tune"
                : $"# WAR AI Vision keymap ({model}) for {packageName} — press Ctrl+Shift+F9 to fine-tune"
        };
        lines.AddRange(bindings);

        var tmpPath = targetPath + ".tmp";
        File.WriteAllText(tmpPath, string.Join('\n', lines) + "\n", new UTF8Encoding(false));
        File.Move(tmpPath, targetPath, overwrite: true);
    }

    private static async Task<(int StatusCode, string Body, string? Error)> PostChatCompletionAsync(
        HttpClient client,
        string endpoint,
        string? apiKey,
        string jsonPayload,
        CancellationToken cancellationToken,
        int? perRequestTimeoutSeconds = null)
    {
        try
        {
            using var reqCts = perRequestTimeoutSeconds.HasValue
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            if (reqCts is not null)
                reqCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(perRequestTimeoutSeconds!.Value, 5, 120)));
            var effectiveToken = reqCts?.Token ?? cancellationToken;

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
            req.Headers.UserAgent.ParseAdd($"WAR-KeymapAI/{DiagnosticsEngine.WarVersion}");
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                if (Uri.TryCreate(endpoint, UriKind.Absolute, out var u) &&
                    u.Host.Contains("cognixx", StringComparison.OrdinalIgnoreCase))
                {
                    req.Headers.TryAddWithoutValidation("X-API-Key", apiKey);
                }
            }
            using var resp = await client.SendAsync(req, effectiveToken);
            var body = await resp.Content.ReadAsStringAsync(effectiveToken);
            return ((int)resp.StatusCode, body, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (0, string.Empty, $"Request timed out after {perRequestTimeoutSeconds}s.");
        }
        catch (Exception ex)
        {
            return (0, string.Empty, ex.Message);
        }
    }

    private static string? ExtractAssistantText(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0)
            {
                var first = choices[0];
                if (first.TryGetProperty("message", out var msg) &&
                    msg.TryGetProperty("content", out var content) &&
                    content.ValueKind == JsonValueKind.String)
                {
                    return content.GetString();
                }
            }
            if (root.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                return txt.GetString();
        }
        catch
        {
        }
        return null;
    }

    private static bool LooksLikeTextOnlyRejection(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        var lower = body.ToLowerInvariant();
        return lower.Contains("messages") ||
               lower.Contains("image") ||
               lower.Contains("vision") ||
               lower.Contains("multimodal") ||
               lower.Contains("text-based") ||
               lower.Contains("content");
    }

    private static string BuildVisionPrompt(string packageName, string? appName, int width, int height) =>
        $$"""
        You are an Android game keymapping assistant for WAR (Tinydroid).
        Inspect the attached game screenshot ({{width}}x{{height}}) for "{{appName ?? packageName}}" ({{packageName}}).
        Identify visible on-screen touch controls (virtual joystick, jump, fire, aim/scope, reload, crouch, inventory, ability buttons).
        Return ONLY valid JSON: {"bindings":["..."]}.
        Allowed line formats (normalized screen coordinates 0.0 to 1.0, origin top-left):
          stick 51 29 47 32 <cx> <cy> <radius>   (WASD joystick; radius 0.06..0.20)
          tap <android_keycode> <x> <y>
          swipe <android_keycode> <x1> <y1> <x2> <y2>
        Common Android keycodes: W=51 A=29 S=47 D=32 Space=62 Shift=59 Ctrl=113 E=33 Q=45 F=34 R=46 C=31 Z=54 X=52 G=35 Tab=61.
        Do NOT use keycodes 3, 4, 131 (F1), or 820. Do NOT invent controls that are not on screen. Max 16 bindings.
        """;

    private static string BuildTextFallbackPrompt(string packageName, string? appName, int width, int height) =>
        $$"""
        You are an Android game keymapping assistant for WAR (Tinydroid).
        No screenshot image is attached. Suggest a sensible default starting keyboard layout for "{{appName ?? packageName}}" ({{packageName}}, screen {{width}}x{{height}}).
        Return ONLY valid JSON: {"bindings":["..."]}.
        Allowed line formats (normalized coordinates 0.0 to 1.0):
          stick 51 29 47 32 <cx> <cy> <radius>   (WASD joystick; radius 0.08..0.16)
          tap <android_keycode> <x> <y>
        Common Android keycodes: W=51 A=29 S=47 D=32 Space=62 Shift=59 E=33 Q=45 F=34 R=46 C=31 G=35 Tab=61.
        Do NOT use keycodes 3, 4, 131 (F1), or 820. Max 8 bindings.
        """;

    private static string TrimForDisplay(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var clean = DiagnosticsEngine.RedactSecrets(text.Trim());
        return clean.Length > maxLen ? clean[..maxLen] + "..." : clean;
    }

    private static void WritePngChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)data.Length);
        s.Write(lenBuf);
        s.Write(type);
        if (data.Length > 0) s.Write(data);

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc32(crc, type);
        crc = UpdateCrc32(crc, data);
        Span<byte> crcBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBuf, ~crc);
        s.Write(crcBuf);
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : (c >> 1);
            table[n] = c;
        }
        return table;
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
