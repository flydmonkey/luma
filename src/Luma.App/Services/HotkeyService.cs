using System.Runtime.InteropServices;
using Luma.Core.Settings;

namespace Luma.App.Services;

public sealed class HotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int HwndMessage = -3;
    private readonly NativeMethods.WndProc _proc;
    private nint _hwnd;
    private readonly HotkeyRegistry _bindings;

    public event Action? StartPressed;
    public event Action? PausePressed;
    public event Action? StopPressed;
    public event Action? ScreenshotPressed;

    public HotkeyService()
    {
        _bindings = new HotkeyRegistry(
            (id, key) => _hwnd != 0 && NativeMethods.RegisterHotKey(_hwnd, id, key.Modifiers, key.Key),
            id => NativeMethods.UnregisterHotKey(_hwnd, id));
        _proc = WndProc;
        var className = "LumaHotkeyWnd" + Guid.NewGuid().ToString("N");
        var wndClass = new NativeMethods.WndClassEx
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WndClassEx>(),
            lpfnWndProc = _proc,
            hInstance = NativeMethods.GetModuleHandle(null),
            lpszClassName = className
        };
        NativeMethods.RegisterClassEx(ref wndClass);
        _hwnd = NativeMethods.CreateWindowEx(0, className, "LumaHotkeys", 0, 0, 0, 0, 0, HwndMessage, 0, wndClass.hInstance, 0);
    }

    public void Apply(HotkeySettings settings, Action? commit = null, bool startup = false)
    {
        var failed = _bindings.Apply(settings, commit, startup);
        if (failed.Count > 0)
            throw new InvalidOperationException(UiCopy.Tf("hotkey.failed", string.Join(UiCopy.T("list.sep"), failed)));
    }

    public void Dispose()
    {
        _bindings.Dispose();
        if (_hwnd != 0)
        {
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = 0;
        }
    }

    private nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == WmHotkey)
        {
            switch (_bindings.Resolve(wParam.ToInt32()))
            {
                case HotkeyAction.Start: StartPressed?.Invoke(); break;
                case HotkeyAction.Pause: PausePressed?.Invoke(); break;
                case HotkeyAction.Stop: StopPressed?.Invoke(); break;
                case HotkeyAction.Screenshot: ScreenshotPressed?.Invoke(); break;
            }

            return 0;
        }

        return NativeMethods.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    public static string FormatGesture(bool ctrl, bool alt, bool shift, bool win, string key)
    {
        var parts = new List<string>();
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        if (win) parts.Add("Win");
        if (!string.IsNullOrWhiteSpace(key)) parts.Add(key);
        return string.Join("+", parts);
    }

    private static class NativeMethods
    {
        public delegate nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WndClassEx
        {
            public uint cbSize;
            public uint style;
            public WndProc lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public nint hInstance;
            public nint hIcon;
            public nint hCursor;
            public nint hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
            public nint hIconSm;
        }

        [DllImport("user32.dll")] public static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(nint hWnd, int id);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern ushort RegisterClassEx(ref WndClassEx lpwcx);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern nint CreateWindowEx(int dwExStyle, string lpClassName, string lpWindowName, int dwStyle, int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);
        [DllImport("user32.dll")] public static extern bool DestroyWindow(nint hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern nint DefWindowProc(nint hWnd, uint msg, nint wParam, nint lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern nint GetModuleHandle(string? lpModuleName);
    }
}
