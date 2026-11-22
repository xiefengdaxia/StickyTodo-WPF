namespace StickyTodo.Core.Services;

/// <summary>修饰键（数值与 Win32 的 MOD_* 一致，注册时直接按位或）。</summary>
[Flags]
public enum HotKeyModifiers
{
    None = 0,
    Alt = 0x0001,
    Control = 0x0002,
    Shift = 0x0004,
    Win = 0x0008,
}

/// <summary>
/// 全局快捷键的文本表达（如 "F1"、"Ctrl+Alt+N"）与虚拟键码之间的转换。
///
/// <para>规则：</para>
/// <list type="bullet">
/// <item>修饰键可写 Ctrl/Control、Alt、Shift、Win/Windows，大小写随意，顺序不限；</item>
/// <item>主键支持 A-Z、0-9、F1-F24，以及 Space / Tab / Insert / Delete / Home / End /
/// PageUp / PageDown / PrintScreen / 方向键；</item>
/// <item>不带修饰键时只允许 F1-F24 与 PrintScreen（单独的字母/数字会吃掉正常输入）。</item>
/// </list>
/// </summary>
public readonly record struct HotKeyGesture(HotKeyModifiers Modifiers, int VirtualKey)
{
    /// <summary>默认快捷键（也是「恢复默认」用的值）。</summary>
    public static class Defaults
    {
        public const string NewTodo = "Ctrl+Alt+N";
        public const string ToggleBoards = "Ctrl+Alt+H";
        public const string LockActive = "Ctrl+Alt+L";
        public const string Snip = "F1";
        public const string RecordGif = "F2";
        public const string PinAgain = "F3";
        public const string StopRecord = "F4";
    }

    private static readonly Dictionary<string, int> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Space"] = 0x20,
        ["Tab"] = 0x09,
        ["Enter"] = 0x0D,
        ["Esc"] = 0x1B,
        ["Escape"] = 0x1B,
        ["Insert"] = 0x2D,
        ["Delete"] = 0x2E,
        ["Home"] = 0x24,
        ["End"] = 0x23,
        ["PageUp"] = 0x21,
        ["PageDown"] = 0x22,
        ["PrintScreen"] = 0x2C,
        ["ArrowLeft"] = 0x25,
        ["ArrowRight"] = 0x27,
        ["ArrowUp"] = 0x26,
        ["ArrowDown"] = 0x28,
    };

    /// <summary>文本形式的规范写法（Ctrl+Alt+Shift+Win + 键名）。</summary>
    public string Text => Format(Modifiers, VirtualKey);

    /// <summary>
    /// 解析用户输入。失败（空、多个主键、未知键名、裸字母）返回 false。
    /// </summary>
    public static bool TryParse(string? text, out HotKeyGesture gesture)
    {
        gesture = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        var modifiers = HotKeyModifiers.None;
        var keyName = string.Empty;

        foreach (var part in parts)
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifiers |= HotKeyModifiers.Control;
                    break;
                case "alt":
                    modifiers |= HotKeyModifiers.Alt;
                    break;
                case "shift":
                    modifiers |= HotKeyModifiers.Shift;
                    break;
                case "win":
                case "windows":
                    modifiers |= HotKeyModifiers.Win;
                    break;
                default:
                    if (keyName.Length > 0)
                    {
                        return false; // 两个主键
                    }

                    keyName = part;
                    break;
            }
        }

        if (keyName.Length == 0 || !TryResolveKey(keyName, out var vk))
        {
            return false;
        }

        // 裸字母/数字会把正常打字变成快捷键，只允许功能键与 PrintScreen
        if (modifiers == HotKeyModifiers.None && !IsBareAllowedKey(vk))
        {
            return false;
        }

        gesture = new HotKeyGesture(modifiers, vk);
        return true;
    }

    /// <summary>解析失败时回落到默认值（设置读出来先过这一层，坏数据不会让服务启动不了）。</summary>
    public static string Normalize(string? text, string fallback) =>
        TryParse(text, out var gesture) ? gesture.Text : fallback;

    /// <summary>从虚拟键码 + 修饰键反推文本（界面捕获按键时用）。</summary>
    public static string? FormatFromVirtualKey(HotKeyModifiers modifiers, int virtualKey) =>
        NameOf(virtualKey) is null ? null : Format(modifiers, virtualKey);

    /// <summary>键名（规范写法）；不认识的键返回 null。</summary>
    public static string? NameOf(int virtualKey)
    {
        if (virtualKey is >= 0x41 and <= 0x5A)
        {
            return ((char)virtualKey).ToString();
        }

        if (virtualKey is >= 0x30 and <= 0x39)
        {
            return ((char)virtualKey).ToString();
        }

        if (virtualKey is >= 0x70 and <= 0x87)
        {
            return "F" + (virtualKey - 0x70 + 1);
        }

        return NamedKeys.FirstOrDefault(pair => pair.Value == virtualKey).Key;
    }

    private static bool TryResolveKey(string name, out int virtualKey)
    {
        virtualKey = 0;

        if (name.Length == 1)
        {
            var c = char.ToUpperInvariant(name[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                virtualKey = c;
                return true;
            }
        }

        if (name.Length is 2 or 3 && (name[0] is 'F' or 'f') && int.TryParse(name[1..], out var number) &&
            number is >= 1 and <= 24)
        {
            virtualKey = 0x70 + number - 1;
            return true;
        }

        if (NamedKeys.TryGetValue(name, out virtualKey))
        {
            return true;
        }

        virtualKey = 0;
        return false;
    }

    private static bool IsBareAllowedKey(int virtualKey) =>
        virtualKey is >= 0x70 and <= 0x87 || virtualKey == 0x2C;

    private static string Format(HotKeyModifiers modifiers, int virtualKey)
    {
        var parts = new List<string>(5);
        if (modifiers.HasFlag(HotKeyModifiers.Control))
        {
            parts.Add("Ctrl");
        }

        if (modifiers.HasFlag(HotKeyModifiers.Alt))
        {
            parts.Add("Alt");
        }

        if (modifiers.HasFlag(HotKeyModifiers.Shift))
        {
            parts.Add("Shift");
        }

        if (modifiers.HasFlag(HotKeyModifiers.Win))
        {
            parts.Add("Win");
        }

        parts.Add(NameOf(virtualKey) ?? "?");
        return string.Join('+', parts);
    }
}