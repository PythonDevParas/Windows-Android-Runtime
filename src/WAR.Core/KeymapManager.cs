using System.Globalization;
using System.Text;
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
        ["DIGIT0"] = 7, ["DIGIT1"] = 8, ["DIGIT2"] = 9, ["DIGIT3"] = 10, ["DIGIT4"] = 11,
        ["DIGIT5"] = 12, ["DIGIT6"] = 13, ["DIGIT7"] = 14, ["DIGIT8"] = 15, ["DIGIT9"] = 16,
        ["NUM0"] = 7, ["NUM1"] = 8, ["NUM2"] = 9, ["NUM3"] = 10, ["NUM4"] = 11,
        ["NUM5"] = 12, ["NUM6"] = 13, ["NUM7"] = 14, ["NUM8"] = 15, ["NUM9"] = 16,
        ["UP"] = 19, ["ARROW_UP"] = 19, ["DOWN"] = 20, ["ARROW_DOWN"] = 20,
        ["LEFT"] = 21, ["ARROW_LEFT"] = 21, ["RIGHT"] = 22, ["ARROW_RIGHT"] = 22,
        ["SPACE"] = 62, ["ENTER"] = 66, ["RETURN"] = 66, ["TAB"] = 61, ["DEL"] = 67, ["BACKSPACE"] = 67,
        ["SHIFT"] = 59, ["LSHIFT"] = 59, ["RSHIFT"] = 60,
        ["CTRL"] = 113, ["LCTRL"] = 113, ["RCTRL"] = 114,
        ["ALT"] = 57, ["LALT"] = 57, ["RALT"] = 58,
        ["ESC"] = 111, ["ESCAPE"] = 111, ["COMMA"] = 55, ["PERIOD"] = 56, ["MINUS"] = 69, ["EQUALS"] = 70,
        ["PAGE_UP"] = 92, ["PAGE_DOWN"] = 93, ["END"] = 123,
        ["F1"] = 131, ["F2"] = 132, ["F3"] = 133, ["F4"] = 134, ["F5"] = 135, ["F6"] = 136,
        ["F7"] = 137, ["F8"] = 138, ["F9"] = 139, ["F10"] = 140, ["F11"] = 141, ["F12"] = 142,
        // Tinydroid host-only gamepad sources (800..819; 820 is reserved cancel).
        ["PAD_A"] = 800, ["PAD_B"] = 801, ["PAD_X"] = 802, ["PAD_Y"] = 803,
        ["PAD_L1"] = 804, ["PAD_R1"] = 805, ["PAD_L2"] = 806, ["PAD_R2"] = 807,
        ["PAD_SELECT"] = 808, ["PAD_START"] = 809, ["PAD_L3"] = 810, ["PAD_R3"] = 811,
        ["PAD_DPAD_UP"] = 812, ["PAD_DPAD_DOWN"] = 813, ["PAD_DPAD_LEFT"] = 814, ["PAD_DPAD_RIGHT"] = 815,
        ["PAD_L_UP"] = 816, ["PAD_L_DOWN"] = 817, ["PAD_L_LEFT"] = 818, ["PAD_L_RIGHT"] = 819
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
        // Parse numeric Android keycodes FIRST so "3" (Home) and "4" (Back) are never
        // misinterpreted as digit key names (use DIGIT3 / 10 for the number key '3').
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out keyCode))
        {
            return keyCode is >= 1 and < 1000 && !ReservedKeyCodes.Contains(keyCode);
        }
        if (KeyNameMap.TryGetValue(trimmed, out var mapped))
        {
            keyCode = mapped;
            return keyCode is >= 1 and < 1000 && !ReservedKeyCodes.Contains(keyCode);
        }
        return false;
    }

    /// <summary>
    /// Validates a target keycode for "key &lt;from&gt; &lt;to&gt;" (core/src/keymap.rs rejects 800..=820).
    /// </summary>
    public static bool TryParseTargetKeyCode(string raw, out int keyCode) =>
        TryParseKeyCode(raw, out keyCode) && keyCode is not (>= 800 and <= 820);

    public static bool TryParseCoord(string raw, out double value)
    {
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            return false;
        return double.IsFinite(value) && value is >= 0.0 and <= 1.0;
    }

    public static OperationResult ApplyPreset(string dataDirectory, string packageName, string presetName)
    {
        var path = ResolveKeymapFilePath(dataDirectory, packageName);
        if (path is null)
            return OperationResult.Fail("INVALID_PACKAGE", "Invalid package name or Tinydroid data directory.");

        var norm = (presetName ?? string.Empty).Trim().ToLowerInvariant();
        string[] lines = norm switch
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
            "shooter" or "fps" =>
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
            $"Applied '{norm}' keymap to {packageName} ({path}). Restart the app or open/close Ctrl+Shift+F9 in-game to reload.");
    }

    public static OperationResult AppendBinding(string dataDirectory, string packageName, string bindingLine)
    {
        var path = ResolveKeymapFilePath(dataDirectory, packageName);
        if (path is null)
            return OperationResult.Fail("INVALID_PACKAGE", "Invalid package name or Tinydroid data directory.");

        var newKeys = ExtractPressedKeys(bindingLine, out bool valid);
        if (!valid || newKeys.Count == 0)
        {
            return OperationResult.Fail("INVALID_BINDING", $"Invalid keymap binding '{bindingLine}'.");
        }

        // Remove "off" and any earlier binding sharing a trigger key so the new line
        // actually takes effect (core/src/keymap.rs stops at the FIRST matching entry).
        var existing = new List<string>();
        if (File.Exists(path))
        {
            foreach (var raw in File.ReadAllLines(path))
            {
                var trimmed = raw.Trim();
                if (trimmed.Equals("off", StringComparison.OrdinalIgnoreCase)) continue;
                var lineKeys = ExtractPressedKeys(trimmed, out bool lineValid);
                if (lineValid && lineKeys.Any(newKeys.Contains)) continue;
                existing.Add(raw);
            }
        }
        existing.Add(bindingLine.Trim());
        WriteLines(path, existing);
        return OperationResult.Ok(
            $"Saved mapping '{bindingLine.Trim()}' for {packageName}. Restart the app or open/close Ctrl+Shift+F9 in-game to reload.");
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

    internal static HashSet<int> ExtractPressedKeys(string? line, out bool isValid)
    {
        isValid = false;
        var keys = new HashSet<int>();
        if (string.IsNullOrWhiteSpace(line)) return keys;
        var parts = line.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts[0].StartsWith('#')) return keys;

        var verb = parts[0].ToLowerInvariant();
        if (verb == "tap" && parts.Length == 4 &&
            TryParseKeyCode(parts[1], out int tk) &&
            TryParseCoord(parts[2], out _) &&
            TryParseCoord(parts[3], out _))
        {
            keys.Add(tk);
            isValid = true;
        }
        else if (verb == "swipe" && parts.Length == 6 &&
                 TryParseKeyCode(parts[1], out int sk) &&
                 TryParseCoord(parts[2], out _) &&
                 TryParseCoord(parts[3], out _) &&
                 TryParseCoord(parts[4], out _) &&
                 TryParseCoord(parts[5], out _))
        {
            keys.Add(sk);
            isValid = true;
        }
        else if (verb == "stick" && parts.Length == 8 &&
                 TryParseKeyCode(parts[1], out int u) &&
                 TryParseKeyCode(parts[2], out int l) &&
                 TryParseKeyCode(parts[3], out int d) &&
                 TryParseKeyCode(parts[4], out int r) &&
                 TryParseCoord(parts[5], out _) &&
                 TryParseCoord(parts[6], out _) &&
                 TryParseCoord(parts[7], out _))
        {
            keys.Add(u);
            keys.Add(l);
            keys.Add(d);
            keys.Add(r);
            isValid = keys.Count == 4;
        }
        else if (verb == "key" && parts.Length == 3 &&
                 TryParseKeyCode(parts[1], out int from) &&
                 TryParseTargetKeyCode(parts[2], out _))
        {
            keys.Add(from);
            isValid = true;
        }
        return keys;
    }

    private static void WriteLines(string path, IEnumerable<string> lines)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        if (File.Exists(path))
        {
            try { File.Copy(path, path + ".bak", overwrite: true); } catch { }
        }
        // Write Unix LF line endings (UTF-8 no BOM) matching TinyDroid's Keymap.java.
        var content = string.Join('\n', lines) + "\n";
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}
