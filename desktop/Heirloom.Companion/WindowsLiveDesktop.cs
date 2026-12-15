using System.Runtime.InteropServices;
using System.Windows.Automation;
using Heirloom.BoxCore;

namespace Heirloom.Companion;

/// <summary>Windows driver for Live Control. macOS and Linux use <see cref="UnsupportedDesktop"/> until they have one.</summary>
internal sealed class WindowsLiveDesktop : ILiveDesktop
{
    public string Platform => "windows";

    public bool CanCapture => true;

    public bool CanInject => true;

    public void Perform(LiveStep step)
    {
        switch (step.Verb)
        {
            case LiveVerb.LaunchApp:
                Launch(Arg(step, "name"));
                break;
            case LiveVerb.FocusWindow:
                Focus(Arg(step, "name"));
                break;
            case LiveVerb.SnapWindows:
                Snap(Arg(step, "left"), Arg(step, "right"));
                break;
            case LiveVerb.OpenUrl:
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Arg(step, "url")) { UseShellExecute = true });
                break;
            case LiveVerb.Click:
                if (int.TryParse(Arg(step, "x"), out var x) && int.TryParse(Arg(step, "y"), out var y))
                {
                    WinInput.Click(x, y);
                }

                break;
            case LiveVerb.TypeText:
                WinInput.Type(Arg(step, "text"));
                break;
            case LiveVerb.SeekVideo:
                break;
        }
    }

    public static UiNode? NodeAt(int x, int y)
    {
        try
        {
            var element = AutomationElement.FromPoint(new System.Windows.Point(x, y));
            if (element is null)
            {
                return null;
            }

            var rect = element.Current.BoundingRectangle;
            var password = element.Current.IsPassword || element.Current.ControlType == ControlType.Edit && element.Current.IsPassword;
            return new UiNode(
                element.Current.Name ?? "",
                element.Current.AutomationId ?? "",
                new PixelRect((int)rect.X, (int)rect.Y, Math.Max(0, (int)rect.Width), Math.Max(0, (int)rect.Height)),
                password,
                string.IsNullOrEmpty(element.Current.AutomationId) ? 0.5 : 0.9);
        }
        catch
        {
            return null;
        }
    }

    public static bool Invoke(UiNode node)
    {
        try
        {
            var element = Find(node);
            if (element is null)
            {
                return false;
            }

            if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke) && invoke is InvokePattern pattern)
            {
                pattern.Invoke();
                return true;
            }

            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var value) && value is ValuePattern values && !values.Current.IsReadOnly)
            {
                return true;
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private static AutomationElement? Find(UiNode node)
    {
        if (node.AutomationId.Length > 0)
        {
            return AutomationElement.RootElement.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, node.AutomationId));
        }

        if (node.Name.Length > 0)
        {
            return AutomationElement.RootElement.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, node.Name));
        }

        return null;
    }

    private static void Launch(string name)
    {
        if (name.Length == 0)
        {
            return;
        }

        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(name) { UseShellExecute = true });
    }

    private static void Focus(string title)
    {
        var hwnd = FindWindow(null, title);
        if (hwnd != IntPtr.Zero)
        {
            SetForegroundWindow(hwnd);
        }
    }

    private static void Snap(string leftTitle, string rightTitle)
    {
        var width = Math.Max(1, GetSystemMetrics(0));
        var height = Math.Max(1, GetSystemMetrics(1));
        var left = FindWindow(null, leftTitle);
        var right = FindWindow(null, rightTitle);
        if (left != IntPtr.Zero)
        {
            SetWindowPos(left, IntPtr.Zero, 0, 0, width / 2, height, 0x0040);
        }

        if (right != IntPtr.Zero)
        {
            SetWindowPos(right, IntPtr.Zero, width / 2, 0, width / 2, height, 0x0040);
        }
    }

    private static string Arg(LiveStep step, string key) =>
        step.Args.TryGetValue(key, out var value) ? value : "";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}

internal static class WinInput
{
    public static void Click(int x, int y)
    {
        Move(x, y);
        Send(0, 0, 0, 0x0002);
        Send(0, 0, 0, 0x0004);
    }

    public static void Move(int x, int y)
    {
        var sx = x * 65535 / Math.Max(1, GetSystemMetrics(0));
        var sy = y * 65535 / Math.Max(1, GetSystemMetrics(1));
        Send(sx, sy, 0, 0x8001);
    }

    public static void Type(string text)
    {
        foreach (var character in text)
        {
            SendKey(character, false);
            SendKey(character, true);
        }
    }

    private static void Send(int x, int y, uint data, uint flags)
    {
        var input = new INPUT
        {
            type = 0,
            mi = new MOUSEINPUT { dx = x, dy = y, mouseData = data, dwFlags = flags },
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static void SendKey(char character, bool up)
    {
        var input = new INPUT
        {
            type = 1,
            ki = new KEYBDINPUT
            {
                wScan = character,
                dwFlags = 0x0004 | (up ? 0x0002u : 0),
            },
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr extra;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUT
    {
        [FieldOffset(0)] public int type;
        [FieldOffset(8)] public MOUSEINPUT mi;
        [FieldOffset(8)] public KEYBDINPUT ki;
    }
}

/// <summary>Low-level hook. Physical input yields. Injected input (LLMHF_INJECTED / LLKHF_INJECTED) does not.</summary>
internal sealed class PhysicalInputHook : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WhKeyboardLl = 13;

    private readonly Action<InputDevice, int> _onInput;
    private HookProc? _mouseProc;
    private HookProc? _keyProc;
    private IntPtr _mouse;
    private IntPtr _key;

    public PhysicalInputHook(Action<InputDevice, int> onInput) => _onInput = onInput;

    public void Install()
    {
        if (_mouse != IntPtr.Zero)
        {
            return;
        }

        _mouseProc = Mouse;
        _keyProc = Key;
        var module = GetModuleHandle(null);
        _mouse = SetWindowsHookEx(WhMouseLl, _mouseProc, module, 0);
        _key = SetWindowsHookEx(WhKeyboardLl, _keyProc, module, 0);
    }

    public void Dispose()
    {
        if (_mouse != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouse);
            _mouse = IntPtr.Zero;
        }

        if (_key != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_key);
            _key = IntPtr.Zero;
        }
    }

    private IntPtr Mouse(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            _onInput(InputDevice.Mouse, (int)info.flags);
        }

        return CallNextHookEx(_mouse, code, wParam, lParam);
    }

    private IntPtr Key(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            _onInput(InputDevice.Keyboard, (int)info.flags);
        }

        return CallNextHookEx(_key, code, wParam, lParam);
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr extra;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);
}
