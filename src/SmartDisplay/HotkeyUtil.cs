using static SmartDisplay.NativeMethods;

namespace SmartDisplay;

internal readonly struct HotkeySpec
{
    public uint Modifiers { get; init; }
    public uint VirtualKey { get; init; }
    public string Normalized { get; init; }
    public bool IsValid { get; init; }
}

internal static class HotkeyUtil
{
    public static bool TryParse(string text, out HotkeySpec spec)
    {
        spec = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var raw = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (raw.Length == 0) return false;

        uint mods = 0;
        var modNames = new List<string>();
        for (int i = 0; i < raw.Length - 1; i++)
        {
            string m = raw[i].ToLowerInvariant();
            switch (m)
            {
                case "ctrl":
                case "control":
                    mods |= MOD_CONTROL; modNames.Add("Ctrl"); break;
                case "alt":
                    mods |= MOD_ALT; modNames.Add("Alt"); break;
                case "shift":
                    mods |= MOD_SHIFT; modNames.Add("Shift"); break;
                case "win":
                case "windows":
                case "super":
                    mods |= MOD_WIN; modNames.Add("Win"); break;
                default:
                    return false;
            }
        }

        if (mods == 0) return false; // 必须带修饰键，避免抢占普通按键

        string key = raw[^1].Trim();
        uint vk;
        if (key.Length == 1)
        {
            char c = char.ToUpperInvariant(key[0]);
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
            {
                vk = c;
                key = c.ToString();
            }
            else return false;
        }
        else if (key.Length >= 2 && key.Length <= 3 && (key[0] == 'F' || key[0] == 'f') &&
                 int.TryParse(key[1..], out int fn) && fn >= 1 && fn <= 24)
        {
            vk = (uint)(0x70 + fn - 1);
            key = "F" + fn;
        }
        else
        {
            switch (key.ToLowerInvariant())
            {
                case "space": vk = 0x20; key = "Space"; break;
                case "insert": vk = 0x2D; key = "Insert"; break;
                case "delete": vk = 0x2E; key = "Delete"; break;
                case "home": vk = 0x24; key = "Home"; break;
                case "end": vk = 0x23; key = "End"; break;
                case "pageup": vk = 0x21; key = "PageUp"; break;
                case "pagedown": vk = 0x22; key = "PageDown"; break;
                default: return false;
            }
        }

        // 规范顺序 Ctrl+Alt+Shift+Win+Key
        var ordered = new List<string>();
        if ((mods & MOD_CONTROL) != 0) ordered.Add("Ctrl");
        if ((mods & MOD_ALT) != 0) ordered.Add("Alt");
        if ((mods & MOD_SHIFT) != 0) ordered.Add("Shift");
        if ((mods & MOD_WIN) != 0) ordered.Add("Win");
        ordered.Add(key);

        spec = new HotkeySpec
        {
            Modifiers = mods | MOD_NOREPEAT,
            VirtualKey = vk,
            Normalized = string.Join("+", ordered),
            IsValid = true,
        };
        return true;
    }
}
