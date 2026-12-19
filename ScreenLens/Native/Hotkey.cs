using System.Windows.Input;

namespace ScreenLens.Native;

/// <summary>
/// 단축키 하나 (보조 키 + 키). 설정에는 "F1", "Ctrl+Shift+T" 같은 글자로 저장한다.
/// 키 이름은 WPF의 Key 이름을 쓰되, 숫자·PageUp 같은 몇 개는 사람이 읽기 쉬운 이름으로 바꾼다.
/// </summary>
internal readonly record struct Hotkey(ModifierKeys Modifiers, Key Key)
{
    private static readonly (Key Key, string Name)[] Names =
    [
        (Key.D0, "0"), (Key.D1, "1"), (Key.D2, "2"), (Key.D3, "3"), (Key.D4, "4"),
        (Key.D5, "5"), (Key.D6, "6"), (Key.D7, "7"), (Key.D8, "8"), (Key.D9, "9"),
        (Key.Prior, "PageUp"), (Key.Next, "PageDown"), (Key.Return, "Enter"), (Key.Back, "Backspace"),
        (Key.Capital, "CapsLock"), (Key.Scroll, "ScrollLock"), (Key.Snapshot, "PrintScreen"),
    ];

    /// <summary>Win32 RegisterHotKey에 넘길 보조 키 값.</summary>
    public uint Win32Modifiers =>
        (Modifiers.HasFlag(ModifierKeys.Control) ? Win32.MOD_CONTROL : 0)
        | (Modifiers.HasFlag(ModifierKeys.Alt) ? Win32.MOD_ALT : 0)
        | (Modifiers.HasFlag(ModifierKeys.Shift) ? Win32.MOD_SHIFT : 0)
        | (Modifiers.HasFlag(ModifierKeys.Windows) ? Win32.MOD_WIN : 0);

    public uint VirtualKey => (uint)KeyInterop.VirtualKeyFromKey(Key);

    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(KeyName(Key));
        return string.Join("+", parts);
    }

    public static string KeyName(Key key)
    {
        foreach (var (k, n) in Names) if (k == key) return n;
        return key.ToString();
    }

    /// <summary>"Ctrl+Shift+T" → Hotkey. 빈 칸이나 읽을 수 없는 글자면 null.</summary>
    public static Hotkey? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return null;
        var mods = ModifierKeys.None;
        foreach (var p in parts[..^1])
        {
            switch (p.ToLowerInvariant())
            {
                case "ctrl" or "control": mods |= ModifierKeys.Control; break;
                case "alt": mods |= ModifierKeys.Alt; break;
                case "shift": mods |= ModifierKeys.Shift; break;
                case "win" or "windows": mods |= ModifierKeys.Windows; break;
                default: return null;
            }
        }
        var last = parts[^1];
        foreach (var (k, n) in Names)
            if (string.Equals(n, last, StringComparison.OrdinalIgnoreCase)) return new Hotkey(mods, k);
        return Enum.TryParse<Key>(last, true, out var key) && key != Key.None ? new Hotkey(mods, key) : null;
    }

    /// <summary>
    /// 단축키로 써도 되는지. 안 되면 이유를 돌려준다.
    /// 보조 키 없는 글자·숫자 키를 전역 단축키로 잡으면 모든 프로그램에서 그 글자를 칠 수 없게 된다.
    /// </summary>
    public string? Problem()
    {
        if (Key is Key.F12 && Modifiers == ModifierKeys.None) return "F12는 Windows가 디버거용으로 잡아 둬서 쓸 수 없어요.";
        if (Modifiers == ModifierKeys.Alt && Key is Key.F4 or Key.Tab or Key.Escape or Key.Space)
            return $"{this} 키는 Windows 기본 동작(창 닫기·창 전환·창 메뉴)이라 쓸 수 없어요.";
        var fKey = Key is >= Key.F1 and <= Key.F24;
        var plainOk = fKey || Key is Key.Pause or Key.Scroll or Key.Insert;
        if (!plainOk && (Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0)
            return "이 키는 Ctrl이나 Alt와 함께 눌러 주세요 (혼자 쓰면 다른 프로그램에서 그 키를 쓸 수 없게 돼요).";
        return null;
    }
}
