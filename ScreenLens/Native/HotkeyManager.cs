using System.Windows.Interop;

namespace ScreenLens.Native;

/// <summary>전역 단축키 등록. 보이지 않는 메시지 창 하나로 WM_HOTKEY를 받는다.</summary>
internal sealed class HotkeyManager : IDisposable
{
    private readonly HwndSource _source;
    private readonly Dictionary<int, Action> _actions = new();
    private int _nextId = 1;

    public HotkeyManager()
    {
        _source = new HwndSource(new HwndSourceParameters("ScreenLensHotkeys") { Width = 0, Height = 0, WindowStyle = 0 });
        _source.AddHook(WndProc);
    }

    /// <returns>등록 id. 다른 프로그램이 이미 쓰고 있으면 -1.</returns>
    public int Register(uint modifiers, uint vk, Action action)
    {
        var id = _nextId++;
        if (!Win32.RegisterHotKey(_source.Handle, id, modifiers | Win32.MOD_NOREPEAT, vk)) return -1;
        _actions[id] = action;
        return id;
    }

    public void Unregister(int id)
    {
        if (id <= 0 || !_actions.Remove(id)) return;
        Win32.UnregisterHotKey(_source.Handle, id);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_HOTKEY && _actions.TryGetValue(wParam.ToInt32(), out var action))
        {
            handled = true;
            // Alt가 들어간 단축키라도 Alt를 뗄 때 앞 창의 메뉴가 켜지지 않는다: 단축키로 가로챈 글자도 Windows는
            // '같이 눌린 키'로 셈해서, 앞 창에는 Alt 떼기가 메뉴를 켜지 않는 보통 키 떼기로 간다 (2026-12-14 실측).
            action();
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        foreach (var id in _actions.Keys.ToList()) Win32.UnregisterHotKey(_source.Handle, id);
        _actions.Clear();
        _source.Dispose();
    }
}
