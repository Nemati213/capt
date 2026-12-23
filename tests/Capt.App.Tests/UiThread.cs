using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace Capt.App.Tests;

internal static class DpiSetup
{
    // Before any test reads monitor geometry: match the app manifest, so every coordinate is physical pixels.
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Initialize() => SetProcessDpiAwarenessContext(new IntPtr(-4));

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
}

/// <summary>Runs one WPF application on a dedicated STA thread for all UI tests.</summary>
internal static class UiThread
{
    private static readonly Lazy<Dispatcher> Instance = new(Start);

    public static Dispatcher Dispatcher => Instance.Value;

    public static Task<T> Run<T>(Func<Task<T>> action) => Dispatcher.InvokeAsync(action).Task.Unwrap();

    public static Task Run(Func<Task> action) => Dispatcher.InvokeAsync(action).Task.Unwrap();

    private static Dispatcher Start()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var thread = new Thread(() =>
        {
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Platform.WindowPrivacy.RegisterPopups();
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        })
        { IsBackground = true, Name = "WPF test UI" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task.Result;
    }
}

/// <summary>Real mouse and keyboard input. Used only after checking that Capt's window is under the pointer.</summary>
internal static class Input
{
    private const uint LeftDown = 0x0002, LeftUp = 0x0004, RightDown = 0x0008, RightUp = 0x0010;
    private const uint KeyUp = 0x0002;
    private const ushort VkControl = 0x11, VkMenu = 0x12, VkShift = 0x10;

    // Call only after registering the shortcut in this test process.
    public static void HoldChord(ushort key)
    {
        Key(VkControl, 0);
        Key(VkMenu, 0);
        Key(key, 0);
    }

    /// <summary>Ctrl+Alt(+Shift)+key, pressed and released. Call only after this process owns the combination.</summary>
    public static void Chord(ushort key, bool shift = false)
    {
        Key(VkControl, 0);
        Key(VkMenu, 0);
        if (shift) Key(VkShift, 0);
        Key(key, Extended(key));
        Key(key, Extended(key) | KeyUp);
        if (shift) Key(VkShift, KeyUp);
        Key(VkMenu, KeyUp);
        Key(VkControl, KeyUp);
    }

    /// <summary>One key without modifiers. Call only when Capt's own window is in the foreground.</summary>
    public static async Task Tap(ushort key)
    {
        Key(key, Extended(key));
        Key(key, Extended(key) | KeyUp);
        await Task.Delay(120);
    }

    // Navigation keys sit on the extended block. Without the flag Windows may read them as the numeric keypad.
    private static uint Extended(ushort key) => key is >= 0x21 and <= 0x28 or 0x2D or 0x2E ? 1u : 0u;

    public static void ReleaseChord(ushort key)
    {
        Key(key, KeyUp);
        Key(VkMenu, KeyUp);
        Key(VkControl, KeyUp);
    }

    public static (int X, int Y) Cursor
    {
        get
        {
            GetCursorPos(out var point);
            return (point.X, point.Y);
        }
    }

    public static bool IsOwnWindowAt(int x, int y)
    {
        var window = WindowFromPoint(new POINT { X = x, Y = y });
        GetWindowThreadProcessId(window, out var owner);
        return window != IntPtr.Zero && owner == (uint)Environment.ProcessId;
    }

    public static bool IsOwnWindowForeground()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out var owner);
        return owner == (uint)Environment.ProcessId;
    }

    public static async Task Drag(int fromX, int fromY, int toX, int toY)
    {
        SetCursorPos(fromX, fromY);
        await Task.Delay(80);
        Mouse(LeftDown);
        await Task.Delay(80);
        for (var step = 1; step <= 6; step++)
        {
            SetCursorPos(fromX + (toX - fromX) * step / 6, fromY + (toY - fromY) * step / 6);
            await Task.Delay(40);
        }
        Mouse(LeftUp);
        await Task.Delay(80);
    }

    /// <summary>Presses the left button and drags without releasing it. Always pair with <see cref="ReleaseLeft"/>.</summary>
    public static async Task HoldDrag(int fromX, int fromY, int toX, int toY)
    {
        SetCursorPos(fromX, fromY);
        await Task.Delay(80);
        Mouse(LeftDown);
        await Task.Delay(80);
        await HoldMove((fromX + toX) / 2, (fromY + toY) / 2);
        await HoldMove(toX, toY);
    }

    public static async Task HoldMove(int x, int y)
    {
        SetCursorPos(x, y);
        await Task.Delay(120);
    }

    public static void ReleaseLeft() => Mouse(LeftUp);

    public static async Task RightClick(int x, int y)
    {
        SetCursorPos(x, y);
        await Task.Delay(80);
        Mouse(RightDown);
        Mouse(RightUp);
        await Task.Delay(80);
    }

    public static async Task PressEscape()
    {
        Key(0x1B, 0);
        Key(0x1B, KeyUp);
        await Task.Delay(120);
    }

    public static void MoveTo(int x, int y) => SetCursorPos(x, y);

    private static void Mouse(uint flags)
    {
        var input = new INPUT { Type = 0, Union = new InputUnion { Mouse = new MOUSEINPUT { Flags = flags } } };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static void Key(ushort key, uint flags)
    {
        var input = new INPUT { Type = 1, Union = new InputUnion { Keyboard = new KEYBDINPUT { Key = key, Flags = flags } } };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int Dx, Dy;
        public uint MouseData, Flags, Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT Mouse;
        [FieldOffset(0)] public KEYBDINPUT Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public InputUnion Union;
    }

    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
}
