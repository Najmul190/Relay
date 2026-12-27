using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

sealed class GlobalHotkeyManager : IDisposable
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;
    const uint ModNoRepeat = 0x4000;
    const int WmHotkey = 0x0312;
    const int HotkeyId = 0x524C; // "RL"

    public const uint DefaultModifiers = ModWin | ModShift;
    public const int DefaultVirtualKey = 0x4F; // 'O'

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int vKey);

    const int VkLWin = 0x5B;
    const int VkRWin = 0x5C;

    readonly HwndSource source;
    readonly Action onPressed;
    bool registered;
    bool disposed;

    public bool IsRegistered => registered;
    public string? LastError { get; private set; }

    public GlobalHotkeyManager(Action onPressed)
    {
        this.onPressed = onPressed;
        var parameters = new HwndSourceParameters("RelayGlobalHotkeySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        source = new HwndSource(parameters);
        source.AddHook(WndProc);
    }

    public static bool IsWinKeyDown() =>
        (GetAsyncKeyState(VkLWin) & 0x8000) != 0 || (GetAsyncKeyState(VkRWin) & 0x8000) != 0;

    public bool Apply(AppSettings settings)
    {
        Unregister();
        LastError = null;
        if (!settings.GlobalHotkeyEnabled || settings.GlobalHotkeyModifiers == 0 || settings.GlobalHotkeyVirtualKey == 0)
            return true;

        var mods = (settings.GlobalHotkeyModifiers & (ModAlt | ModControl | ModShift | ModWin)) | ModNoRepeat;
        if (RegisterHotKey(source.Handle, HotkeyId, mods, (uint)settings.GlobalHotkeyVirtualKey))
        {
            registered = true;
            return true;
        }

        var code = Marshal.GetLastWin32Error();
        LastError = code == 1409
            ? $"{Format(settings.GlobalHotkeyModifiers, settings.GlobalHotkeyVirtualKey)} is already reserved by Windows or another app."
            : $"Could not register shortcut (error {code}).";
        return false;
    }

    public void Unregister()
    {
        if (!registered || disposed) return;
        try { UnregisterHotKey(source.Handle, HotkeyId); } catch { }
        registered = false;
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            onPressed();
        }
        return IntPtr.Zero;
    }

    public static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or
        Key.LWin or Key.RWin or
        Key.System;

    public static string Format(uint modifiers, int virtualKey)
    {
        if (modifiers == 0 || virtualKey == 0) return "None";
        var parts = new List<string>(4);
        if ((modifiers & ModWin) != 0) parts.Add("Win");
        if ((modifiers & ModControl) != 0) parts.Add("Ctrl");
        if ((modifiers & ModAlt) != 0) parts.Add("Alt");
        if ((modifiers & ModShift) != 0) parts.Add("Shift");

        var key = KeyInterop.KeyFromVirtualKey(virtualKey);
        parts.Add(FormatKey(key, virtualKey));
        return string.Join(" + ", parts);
    }

    static string FormatKey(Key key, int vk)
    {
        if (key is >= Key.D0 and <= Key.D9) return ((char)('0' + (key - Key.D0))).ToString();
        if (key is >= Key.A and <= Key.Z) return key.ToString();
        if (key is >= Key.F1 and <= Key.F24) return key.ToString();
        return key switch
        {
            Key.Space => "Space",
            Key.OemTilde => "`",
            Key.OemMinus => "-",
            Key.OemPlus => "=",
            Key.OemOpenBrackets => "[",
            Key.OemCloseBrackets => "]",
            Key.OemPipe => "\\",
            Key.OemSemicolon => ";",
            Key.OemQuotes => "'",
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            Key.OemQuestion => "/",
            Key.None => $"VK 0x{vk:X2}",
            _ => key.ToString()
        };
    }

    public void Dispose()
    {
        if (disposed) return;
        Unregister();
        disposed = true;
        source.RemoveHook(WndProc);
        source.Dispose();
    }
}
