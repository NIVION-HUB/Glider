using System.Text.Json;

namespace Glider.Core;

public sealed record GliderPreferences
{
    public List<string> MicrophonePriority { get; init; } = [];
    public string PushToTalkShortcut { get; init; } = "Ctrl+Space";
    public string HandsFreeShortcut { get; init; } = "DoubleTap:RightAlt";
    public bool ShowFloatingPill { get; init; } = true;
}

/// <summary>
/// Persists Microphone Priority ranking, Push-to-Talk &amp; Hands-free shortcuts,
/// and Pill UI preferences cleanly to %LOCALAPPDATA%\Glider\preferences.json.
/// </summary>
public sealed class PreferencesService
{
    public const string AutoDetectEntry = "Auto-detect (Windows default)";
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _path;

    public GliderPreferences Current { get; private set; } = new();

    public PreferencesService(string? filePath = null)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Glider");
        _path = filePath ?? Path.Combine(dir, "preferences.json");
        Load();
    }

    public void Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<GliderPreferences>(File.ReadAllText(_path));
                if (loaded is not null)
                {
                    Current = loaded;
                }
            }
        }
        catch
        {
            Current = new GliderPreferences();
        }
    }

    public void Save(GliderPreferences prefs)
    {
        Current = prefs;
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_path, JsonSerializer.Serialize(prefs, JsonOpts));
        }
        catch
        {
        }
    }

    public static ShortcutBinding ParseShortcut(string? raw, string fallback = "Ctrl+Space")
    {
        if (TryParseShortcut(raw, out var b)) return b;
        TryParseShortcut(fallback, out var fb);
        return fb;
    }

    public static bool TryParseShortcut(string? raw, out ShortcutBinding binding)
    {
        binding = new ShortcutBinding(false, true, false, false, false, 0x20, "Ctrl+Space");
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var s = raw.Trim();
        var isDoubleTap = false;
        if (s.StartsWith("DoubleTap:", StringComparison.OrdinalIgnoreCase))
        {
            isDoubleTap = true;
            s = s["DoubleTap:".Length..].Trim();
        }

        var parts = s.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;

        bool ctrl = false, shift = false, alt = false, win = false;
        uint keyVk = 0;

        for (var i = 0; i < parts.Length; i++)
        {
            var token = parts[i];
            var isLast = i == parts.Length - 1;
            var lower = token.ToLowerInvariant();

            if (!isLast)
            {
                switch (lower)
                {
                    case "ctrl" or "control": ctrl = true; break;
                    case "shift": shift = true; break;
                    case "alt" or "option": alt = true; break;
                    case "win" or "cmd" or "super": win = true; break;
                    default: return false;
                }
                continue;
            }

            if (!TryResolveVirtualKey(token, out keyVk))
            {
                return false;
            }
        }

        var formatted = FormatDisplay(isDoubleTap, ctrl, shift, alt, win, keyVk);
        binding = new ShortcutBinding(isDoubleTap, ctrl, shift, alt, win, keyVk, formatted);
        return true;
    }

    private static string FormatDisplay(bool dbl, bool ctrl, bool shift, bool alt, bool win, uint vk)
    {
        var parts = new List<string>();
        if (ctrl) parts.Add("Ctrl");
        if (shift) parts.Add("Shift");
        if (alt) parts.Add("Alt");
        if (win) parts.Add("Win");
        parts.Add(FormatVkName(vk));
        var chord = string.Join("+", parts);
        return dbl ? $"Double-tap {chord}" : chord;
    }

    public static string FormatVkName(uint vk) => vk switch
    {
        0x20 => "Space",
        0x0D => "Enter",
        0x09 => "Tab",
        0x1B => "Esc",
        0x10 or 0xA0 => "LeftShift",
        0xA1 => "RightShift",
        0x11 or 0xA2 => "LeftCtrl",
        0xA3 => "RightCtrl",
        0x12 or 0xA4 => "LeftAlt",
        0xA5 => "RightAlt",
        0x5B => "LeftWin",
        0x5C => "RightWin",
        >= 0x70 and <= 0x7B => $"F{vk - 0x6F}",
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        _ => $"Key0x{vk:X2}"
    };

    private static bool TryResolveVirtualKey(string token, out uint vk)
    {
        vk = token.ToLowerInvariant() switch
        {
            "space" => 0x20,
            "enter" or "return" => 0x0D,
            "tab" => 0x09,
            "shift" or "leftshift" or "lshift" => 0xA0,
            "rightshift" or "rshift" => 0xA1,
            "ctrl" or "control" or "leftctrl" or "lctrl" => 0xA2,
            "rightctrl" or "rctrl" => 0xA3,
            "alt" or "leftalt" or "lalt" => 0xA4,
            "rightalt" or "ralt" => 0xA5,
            "win" or "leftwin" or "lwin" => 0x5B,
            "rightwin" or "rwin" => 0x5C,
            _ => 0
        };
        if (vk != 0) return true;

        if (token.Length >= 2 && token[0] is 'F' or 'f' &&
            int.TryParse(token[1..], out var fn) && fn is >= 1 and <= 12)
        {
            vk = (uint)(0x6F + fn);
            return true;
        }

        if (token.Length == 1)
        {
            var c = char.ToUpperInvariant(token[0]);
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
            {
                vk = c;
                return true;
            }
        }

        return false;
    }
}
