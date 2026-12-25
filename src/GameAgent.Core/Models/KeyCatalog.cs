namespace GameAgent.Core.Models;

/// <summary>
/// 跨平台键名目录。这里使用 Windows 虚拟键码作为稳定的整数标识；
/// 键名解析在 Core 中完成，WinUI 层只负责把 VK 翻译为扫描码。
/// </summary>
public static class KeyCatalog
{
    private static readonly Dictionary<string, int> Map = Build();

    private static Dictionary<string, int> Build()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var c = 'A'; c <= 'Z'; c++) map[c.ToString()] = c;
        for (var c = '0'; c <= '9'; c++) map[c.ToString()] = c;

        void Add(string name, int vk, params string[] aliases)
        {
            map[name] = vk;
            foreach (var alias in aliases) map[alias] = vk;
        }

        Add("Space", 0x20, " ");
        Add("Enter", 0x0D, "Return");
        Add("Esc", 0x1B, "Escape");
        Add("Tab", 0x09);
        Add("Backspace", 0x08, "Back");
        Add("Shift", 0x10, "LShift", "LeftShift");
        Add("Ctrl", 0x11, "Control", "LControl", "LeftCtrl");
        Add("Alt", 0x12, "LAlt", "LeftAlt");
        Add("Up", 0x26, "ArrowUp");
        Add("Down", 0x28, "ArrowDown");
        Add("Left", 0x25, "ArrowLeft");
        Add("Right", 0x27, "ArrowRight");
        Add("Insert", 0x2D, "Ins");
        Add("Delete", 0x2E, "Del");
        Add("Home", 0x24);
        Add("End", 0x23);
        Add("PageUp", 0x21, "PgUp");
        Add("PageDown", 0x22, "PgDn");
        Add("CapsLock", 0x14);

        for (var i = 1; i <= 12; i++) map[$"F{i}"] = 0x6F + i;

        return map;
    }

    public static bool TryMap(string? key, out int virtualKey)
    {
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(key)) return false;
        var normalized = key.Trim();
        if (normalized.Length == 1 && char.IsLetter(normalized[0]))
            normalized = normalized.ToUpperInvariant();
        return Map.TryGetValue(normalized, out virtualKey);
    }

    public static string Canonicalize(string key) => key.Trim() switch
    {
        var k when k.Length == 1 && char.IsLetter(k[0]) => k.ToUpperInvariant(),
        var k when k.Equals("Escape", StringComparison.OrdinalIgnoreCase) => "Esc",
        var k when k.Equals("Return", StringComparison.OrdinalIgnoreCase) => "Enter",
        var k when k.Equals("Control", StringComparison.OrdinalIgnoreCase) => "Ctrl",
        var k when k.Equals("LShift", StringComparison.OrdinalIgnoreCase) => "Shift",
        var k when k.Equals("ArrowUp", StringComparison.OrdinalIgnoreCase) => "Up",
        var k when k.Equals("ArrowDown", StringComparison.OrdinalIgnoreCase) => "Down",
        var k when k.Equals("ArrowLeft", StringComparison.OrdinalIgnoreCase) => "Left",
        var k when k.Equals("ArrowRight", StringComparison.OrdinalIgnoreCase) => "Right",
        var k when k.Equals(" ", StringComparison.Ordinal) => "Space",
        var k => char.IsLetter(k[0]) && k.Length > 1 ? char.ToUpperInvariant(k[0]) + k[1..] : k
    };

    /// <summary>这些键在 SendInput 中需要 KEYEVENTF_EXTENDEDKEY。</summary>
    public static bool IsExtendedKey(int virtualKey) => virtualKey is
        0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E;

    public static string DescribeSupportedKeys() =>
        "W A S D Q E R F G H Z X C V B N M T Y U I O P J K L、0–9、Space、Enter、Esc、Tab、Shift、Ctrl、Alt、Up/Down/Left/Right、F1–F12、Home/End/PageUp/PageDown/Insert/Delete";
}
