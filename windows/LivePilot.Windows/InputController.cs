using System.Runtime.InteropServices;
using LivePilot.Core;

namespace LivePilot.Windows;

/// <summary>マウスとキーボードを動かす。あわせて、人が自分で動かしたことを見張る。</summary>
public sealed class InputController : IDisposable
{
    private readonly Rectangle _bounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);

    /// <summary>人がマウスを動かした・Esc を 2 回押したとき。画面を持つスレッドで呼ばれる。</summary>
    public event Action<UserActivity>? UserActivity;

    private IntPtr _mouseHook, _keyboardHook;
    private HookProc? _mouseProc, _keyboardProc;   // 回収されないように持っておく
    private Point _lastUserPoint;
    private double _moved;
    private DateTime _lastUserMove = DateTime.MinValue;
    private DateTime _lastEscape = DateTime.MinValue;

    // ---- 見張り

    public void StartMonitoring()
    {
        if (_mouseHook != IntPtr.Zero) return;
        _mouseProc = MouseHook;
        _keyboardProc = KeyboardHook;
        var module = GetModuleHandle(null);
        _mouseHook = SetWindowsHookEx(14, _mouseProc, module, 0);
        _keyboardHook = SetWindowsHookEx(13, _keyboardProc, module, 0);
    }

    private IntPtr MouseHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && wParam == 0x0200)
        {
            var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            // 自分（やほかのソフト）が出した動きには目印が付くので、人の動きだけを数える。
            if ((data.flags & 0x01) == 0)
            {
                var now = DateTime.UtcNow;
                if ((now - _lastUserMove).TotalSeconds > 1) _moved = 0;
                else _moved += Math.Abs(data.pt.X - _lastUserPoint.X) + Math.Abs(data.pt.Y - _lastUserPoint.Y);
                _lastUserMove = now;
                _lastUserPoint = data.pt;
                if (_moved > 40)
                {
                    _moved = 0;
                    UserActivity?.Invoke(Core.UserActivity.Mouse);
                }
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private IntPtr KeyboardHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && wParam == 0x0100)
        {
            var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if (data.vkCode == 0x1B && (data.flags & 0x10) == 0)
            {
                var now = DateTime.UtcNow;
                if ((now - _lastEscape).TotalSeconds < 0.6)
                {
                    _lastEscape = DateTime.MinValue;
                    UserActivity?.Invoke(Core.UserActivity.DoubleEscape);
                }
                else
                {
                    _lastEscape = now;
                }
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    // ---- マウス

    public (double X, double Y) Cursor
    {
        get
        {
            GetCursorPos(out var p);
            return (p.X - _bounds.X, p.Y - _bounds.Y);
        }
    }

    private static void Send(params INPUT[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());

    private static INPUT Mouse(uint flags, int dx = 0, int dy = 0, int data = 0) => new()
    {
        type = 0,
        U = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = (uint)data, dwFlags = flags } },
    };

    public Task MoveAsync(double x, double y)
    {
        // 絶対位置は 0〜65535 に直して渡す（メインの画面が基準）。
        var dx = (int)Math.Round(x * 65535.0 / Math.Max(1, _bounds.Width - 1));
        var dy = (int)Math.Round(y * 65535.0 / Math.Max(1, _bounds.Height - 1));
        Send(Mouse(0x8000 | 0x0001, dx, dy));
        return Task.CompletedTask;
    }

    public async Task ClickAsync((double X, double Y)? at, MouseButton button, int count, IReadOnlyList<ushort> modifiers)
    {
        if (at is { } p)
        {
            await MoveAsync(p.X, p.Y);
            await Task.Delay(30);
        }
        var (down, up) = button switch
        {
            MouseButton.Right => (0x0008u, 0x0010u),
            MouseButton.Middle => (0x0020u, 0x0040u),
            _ => (0x0002u, 0x0004u),
        };
        Modifiers(modifiers, press: true);
        for (var i = 0; i < Math.Max(1, count); i++)
        {
            Send(Mouse(down));
            await Task.Delay(20);
            Send(Mouse(up));
            await Task.Delay(40);
        }
        Modifiers(modifiers, press: false);
    }

    public Task MouseDownAsync()
    {
        Send(Mouse(0x0002));
        return Task.CompletedTask;
    }

    public Task MouseUpAsync()
    {
        Send(Mouse(0x0004));
        return Task.CompletedTask;
    }

    public async Task DragAsync((double X, double Y) from, (double X, double Y) to, IReadOnlyList<ushort> modifiers)
    {
        await MoveAsync(from.X, from.Y);
        await Task.Delay(50);
        Modifiers(modifiers, press: true);
        Send(Mouse(0x0002));
        await Task.Delay(80);
        const int steps = 12;
        for (var i = 1; i <= steps; i++)
        {
            var t = (double)i / steps;
            await MoveAsync(from.X + (to.X - from.X) * t, from.Y + (to.Y - from.Y) * t);
            await Task.Delay(15);
        }
        await Task.Delay(50);
        Send(Mouse(0x0004));
        Modifiers(modifiers, press: false);
    }

    public async Task ScrollAsync((double X, double Y)? at, string direction, int amount, IReadOnlyList<ushort> modifiers)
    {
        if (at is { } p)
        {
            await MoveAsync(p.X, p.Y);
            await Task.Delay(30);
        }
        var delta = 120 * Math.Max(1, amount);
        Modifiers(modifiers, press: true);
        switch (direction)
        {
            case "up": Send(Mouse(0x0800, data: delta)); break;
            case "down": Send(Mouse(0x0800, data: -delta)); break;
            case "left": Send(Mouse(0x1000, data: -delta)); break;
            default: Send(Mouse(0x1000, data: delta)); break;
        }
        Modifiers(modifiers, press: false);
    }

    // ---- キーボード

    private static readonly HashSet<ushort> ExtendedKeys = [0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B];

    private static INPUT Key(ushort vk, bool down)
    {
        var flags = down ? 0u : 0x0002u;
        if (ExtendedKeys.Contains(vk)) flags |= 0x0001;
        return new INPUT
        {
            type = 1,
            U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = (ushort)MapVirtualKey(vk, 0), dwFlags = flags } },
        };
    }

    private static INPUT Unicode(char unit, bool down) => new()
    {
        type = 1,
        U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = unit, dwFlags = 0x0004u | (down ? 0u : 0x0002u) } },
    };

    private static void Modifiers(IReadOnlyList<ushort> modifiers, bool press)
    {
        foreach (var modifier in press ? modifiers : modifiers.Reverse()) Send(Key(modifier, press));
    }

    public async Task TypeAsync(string text)
    {
        var sent = 0;
        foreach (var unit in text.Replace("\r\n", "\n"))
        {
            if (unit == '\n') { Send(Key(0x0D, true), Key(0x0D, false)); }
            else if (unit == '\t') { Send(Key(0x09, true), Key(0x09, false)); }
            else { Send(Unicode(unit, true), Unicode(unit, false)); }
            if (++sent % 16 == 0) await Task.Delay(12);
        }
        await Task.Delay(12);
    }

    public async Task<bool> KeyAsync(string combo, int repeat)
    {
        if (KeyMap.Parse(combo) is not { } parsed) return false;
        for (var i = 0; i < Math.Clamp(repeat, 1, 100); i++)
        {
            Modifiers(parsed.Modifiers, press: true);
            if (parsed.KeyCode is { } key)
            {
                Send(Key(key, true));
                await Task.Delay(15);
                Send(Key(key, false));
            }
            else
            {
                await Task.Delay(50);
            }
            Modifiers(parsed.Modifiers, press: false);
            await Task.Delay(15);
        }
        return true;
    }

    public async Task<bool> HoldKeyAsync(string combo, double seconds)
    {
        if (KeyMap.Parse(combo) is not { } parsed) return false;
        Modifiers(parsed.Modifiers, press: true);
        if (parsed.KeyCode is { } key) Send(Key(key, true));
        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 30)));
        if (parsed.KeyCode is { } release) Send(Key(release, false));
        Modifiers(parsed.Modifiers, press: false);
        return true;
    }

    public void Dispose()
    {
        if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
        if (_keyboardHook != IntPtr.Zero) UnhookWindowsHookEx(_keyboardHook);
        _mouseHook = _keyboardHook = IntPtr.Zero;
    }

    // ---- Windows の関数

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public Point pt;
        public uint mouseData, flags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode, scanCode, flags, time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);
}
