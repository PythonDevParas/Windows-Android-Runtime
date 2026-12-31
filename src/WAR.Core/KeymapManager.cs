using System.Globalization;
using System.Text.RegularExpressions;
using WAR.Core.Models;

namespace WAR.Core;

/// <summary>
/// Manages native Tinydroid key-mapping files under
/// &lt;dataDir&gt;\data\system\keys\&lt;package&gt; using the exact format verified from
/// zhinea/tinydroid core/src/keymap.rs:
///   tap &lt;key&gt; &lt;x&gt; &lt;y&gt;
///   swipe &lt;key&gt; &lt;x1&gt; &lt;y1&gt; &lt;x2&gt; &lt;y2&gt;
///   stick &lt;up&gt; &lt;left&gt; &lt;down&gt; &lt;right&gt; &lt;cx&gt; &lt;cy&gt; &lt;radius&gt;
///   key &lt;from&gt; &lt;to&gt;
///   off
///
/// Users can also press Ctrl+Shift+F9 inside any running game to open
/// Tinydroid's built-in visual drag-and-click Key Editor.
/// </summary>
public static class KeymapManager
{
    private static readonly Regex SafePackageRegex = new(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$", RegexOptions.Compiled);

    // Home (3), Back (4), and gamepad cancel (820) are reserved by Tinydroid.
    private static readonly HashSet<int> ReservedKeyCodes = [3, 4, 820];

    // Android KeyEvent keycodes matching core/src/keymap.rs.
    private static readonly Dictionary<string, int> KeyNameMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["A"] = 29, ["B"] = 30, ["C"] = 31, ["D"] = 32, ["E"] = 33, ["F"] = 34, ["G"] = 35,
        ["H"] = 36, ["I"] = 37, ["J"] = 38, ["K"] = 39, ["L"] = 40, ["M"] = 41, ["N"] = 42,
        ["O"] = 43, ["P"] = 44, ["Q"] = 45, ["R"] = 46, ["S"] = 47, ["T"] = 48, ["U"] = 49,
        ["V"] = 50, ["W"] = 51, ["X"] = 52, ["Y"] = 53, ["Z"] = 54,
        ["0"] = 7, ["1"] = 8, ["2"] = 9, ["3"] = 10, ["4"] = 11,
        ["5"] = 12, ["6"] = 13, ["7"] = 14, ["8"] = 15, ["9"] = 16,
        ["UP"] = 19, ["DOWN"] = 20, ["LEFT"] = 21, ["RIGHT"] = 22,
        ["SPACE"] = 62, ["ENTER"] = 66, ["TAB"] = 61, ["DEL"] = 67, ["BACKSPACE"] = 67,
        ["SHIFT"] = 59, ["LSHIFT"] = 59, ["RSHIFT"] = 60,
        ["CTRL"] = 113, ["LCTRL"] = 113, ["RCTRL"] = 114,
        ["ALT"] = 57, ["LALT"] = 57, ["RALT"] = 58,
        ["ESC"] = 111, ["COMMA"] = 55, ["PERIOD"] = 56, ["MINUS"] = 69, ["EQUALS"] = 70,
        ["F1"] = 131, ["F2"] = 132, ["F3"] = 133, ["F4"] = 134, ["F5"] = 135, ["F6"] = 136,
        ["F7"] = 137, ["F8"] = 138, ["F9"] = 139, ["F10"] = 140, ["F11"] = 141, ["F12"] = 142
    };

    public static string? ResolveKeymapFilePath(string? dataDirectory, string packageName)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || !SafePackageRegex.IsMatch(packageName))
            return null;
        return Path.Combine(dataDirectory, "data", "system", "keys", packageName);
    }

    public static bool TryParseKeyCode(string raw, out int keyCode)
    {
        keyCode = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (KeyNameMap.TryGetValue(trimmed, out var mapped))
        {
            keyCode = mapped;
        }
        else if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out keyCode))
        {
            return false;
        }
        return keyCode is >= 1 and < 1000 && !ReservedKeyCodes.Contains(keyCode);
    }

    public static bool TryParseCoord(string raw, out double value)
    {
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            return false;
        return value is >= 0.0 and <= 1.0;
    }

    public static OperationResult ApplyPreset(string dataDirectory, string packageName, string presetName)
    {
        var path = ResolveKeymapFilePath(dataDirectory, packageName);
        if (path is null)
            return OperationResult.Fail("INVALID_PACKAGE", "Invalid package name or Tinydroid data directory.");

        string[] lines = presetName.ToLowerInvariant() switch
        {
            "minecraft" =>
            [
                "# WAR preset: minecraft (press Ctrl+Shift+F9 in-game to fine-tune positions)",
                "# WASD virtual joystick (left side)",
                "stick 51 29 47 32 0.14 0.72 0.11",
                "# Space = Jump",
                "tap 62 0.89 0.78",
                "# Left Shift = Sneak / Crouch",
                "tap 59 0.79 0.88",
                "# E = Inventory / Menu button",
                "tap 33 0.60 0.92",
                "# Q = Attack / Interact button",
                "tap 45 0.89 0.62",
                "# F = Alternate use / Place button",
                "tap 34 0.79 0.66"
            ],
            "wasd" =>
            [
                "# WAR preset: wasd (press Ctrl+Shift+F9 in-game to fine-tune positions)",
                "stick 51 29 47 32 0.16 0.74 0.12",
                "tap 62 0.88 0.78",
                "tap 33 0.82 0.62",
                "tap 45 0.74 0.82"
            ],
            "shooter" =>
            [
                "# WAR preset: shooter (press Ctrl+Shift+F9 in-game to fine-tune positions)",
                "stick 51 29 47 32 0.15 0.74 0.12",
                "tap 62 0.91 0.72",
                "tap 31 0.88 0.88",
                "tap 46 0.80 0.86",
                "tap 34 0.84 0.56"
            ],
            _ => []
        };

        if (lines.Length == 0)
        {
            return OperationResult.Fail(
                "UNKNOWN_PRESET",
                $"Unknown preset '{presetName}'. Available presets: minecraft, wasd, shooter.");
        }

        WriteLines(path, lines);
        return OperationResult.Ok(
            $"Applied '{presetName}' keymap to {packageName} ({path}). Press Ctrl+Shift+F9 in-game to adjust visually.");
    }

    public static OperationResult AppendBinding(string dataDirectory, string packageName, string bindingLine)
    {
        var path = ResolveKeymapFilePath(dataDirectory, packageName);
        if (path is null)
            return OperationResult.Fail("INVALID_PACKAGE", "Invalid package name or Tinydroid data directory.");

        var existing = File.Exists(path)
            ? File.ReadAllLines(path).Where(l => !l.Trim().Equals("off", StringComparison.OrdinalIgnoreCase)).ToList()
            : [];
        existing.Add(bindingLine);
        WriteLines(path, existing);
        return OperationResult.Ok($"Added mapping '{bindingLine}' to {packageName}.");
    }

    public static OperationResult DisableKeymap(string dataDirectory, string packageName)
    {
        var path = ResolveKeymapFilePath(dataDirectory, packageName);
        if (path is null)
            return OperationResult.Fail("INVALID_PACKAGE", "Invalid package name or Tinydroid data directory.");
        WriteLines(path, ["off"]);
        return OperationResult.Ok($"Key mapping disabled for {packageName}.");
    }

    public static OperationResult ClearKeymap(string dataDirectory, string packageName)
    {
        var path = ResolveKeymapFilePath(dataDirectory, packageName);
        if (path is null)
            return OperationResult.Fail("INVALID_PACKAGE", "Invalid package name or Tinydroid data directory.");
        if (File.Exists(path)) File.Delete(path);
        return OperationResult.Ok($"Cleared key mapping for {packageName}.");
    }

    public static string ReadKeymapText(string dataDirectory, string packageName)
    {
        var path = ResolveKeymapFilePath(dataDirectory, packageName);
        if (path is null || !File.Exists(path))
            return "(no keymap configured; press Ctrl+Shift+F9 in-game or use --preset)";
        return File.ReadAllText(path);
    }

    private static void WriteLines(string path, IEnumerable<string> lines)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        File.WriteAllLines(path, lines);
    }
}
