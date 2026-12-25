using System.Runtime.InteropServices;
using System.Windows.Threading;
using Capt.Core;

namespace Capt.App.Platform;

/// <summary>Why the keys go to a window instead of the typed question.</summary>
internal enum TypingPause { None, OwnWindow, HigherRights }

internal interface ITypingKeyboard : IDisposable
{
    /// <summary>State of the window that would get the keys now.</summary>
    TypingPause Pause { get; }
    /// <summary>Leaves every key to Windows for a while, for example during a region selection.</summary>
    bool Suspended { get; set; }
    /// <summary>Returns false when Windows refused the hook. <paramref name="receive"/> runs on the calling thread.</summary>
    bool Start(Action<TypedInput> receive);
    void Stop();
}

/// <summary>
/// Receives the keyboard instead of the active program, which keeps its focus. The low-level hook exists only between
/// <see cref="Start"/> and <see cref="Stop"/>. It has its own thread: Windows passes a key on to the program
/// when the hook answers late, and the UI thread can be busy.
/// </summary>
internal sealed class KeyboardTyping(Func<Hotkey, bool> owned) : ITypingKeyboard
{
    private const int VkShift = 0x10, VkControl = 0x11, VkAlt = 0x12, VkCapsLock = 0x14, VkLeftWin = 0x5B, VkRightWin = 0x5C;
    private Session? _session;
    private volatile bool _suspended;

    public bool Suspended { get => _suspended; set => _suspended = value; }

    // The program in front when the typing began. Capt's own window counts only if the user opened it later.
    private IntPtr _home;

    public TypingPause Pause
    {
        get
        {
            var window = Native.GetForegroundWindow();
            return IsOwnWindow(window) ? TypingPause.OwnWindow
                : Desktop.HasHigherRights(Desktop.ProcessOf(window)) ? TypingPause.HigherRights : TypingPause.None;
        }
    }

    private bool IsOwnWindow(IntPtr window) =>
        window != _home && Desktop.ProcessOf(window) == (uint)Environment.ProcessId;

    public bool Start(Action<TypedInput> receive)
    {
        Stop();
        _suspended = false;
        _home = Native.GetForegroundWindow();
        var session = new Session(this, receive);
        if (!session.Start()) return false;
        _session = session;
        return true;
    }

    public void Stop()
    {
        _session?.Stop();
        _session = null;
        _home = IntPtr.Zero;
    }

    public void Dispose() => Stop();

    /// <summary>One hook with its thread. A stopped session never delivers a key that was still on its way.</summary>
    private sealed class Session
    {
        private readonly KeyboardTyping _owner;
        private readonly Action<TypedInput> _receive;
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
        private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly KeyCharacters _characters = new();
        private readonly TypingKeys _keys;
        // Windows keeps a raw pointer to the callback while the hook is installed.
        private readonly Native.KeyboardHook _callback;
        private volatile bool _active = true;
        private uint _thread;

        public Session(KeyboardTyping owner, Action<TypedInput> receive)
        {
            _owner = owner;
            _receive = receive;
            _callback = OnKey;
            _keys = new TypingKeys(owner.Owned, stroke => _characters.Read(stroke,
                (Native.GetKeyState(VkCapsLock) & 1) != 0, KeyCharacters.ActiveLayout()));
        }

        public bool Start()
        {
            var thread = new Thread(Run) { IsBackground = true, Name = "Capt typing", Priority = ThreadPriority.Highest };
            thread.Start();
            return _ready.Task.Result;
        }

        public void Stop()
        {
            _active = false;
            Native.PostThreadMessage(_thread, Native.WmQuit, IntPtr.Zero, IntPtr.Zero);
        }

        private void Run()
        {
            _thread = Native.GetCurrentThreadId();
            // Creates the message queue, so an immediate stop is not lost.
            Native.PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
            var hook = Native.SetWindowsHookEx(Native.HookKeyboardLowLevel, _callback, Native.GetModuleHandle(null), 0);
            _ready.SetResult(hook != IntPtr.Zero);
            if (hook == IntPtr.Zero) return;
            while (Native.GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
            Native.UnhookWindowsHookEx(hook);
            _characters.Reset();
        }

        private IntPtr OnKey(int code, IntPtr message, IntPtr data)
        {
            if (code == 0 && _active)
            {
                var pressed = Marshal.PtrToStructure<Native.KeyboardHookData>(data);
                var key = (int)pressed.Key;
                var stroke = new KeyStroke(key, pressed.Scan, (pressed.Flags & Native.HookKeyUp) == 0, Modifiers(),
                    IsDown(VkLeftWin) || IsDown(VkRightWin), IsDown(key));
                var paused = _owner._suspended || _owner.IsOwnWindow(Native.GetForegroundWindow());
                if (_keys.Take(stroke, paused, out var input))
                {
                    if (input is { } typed)
                        _dispatcher.BeginInvoke(() => { if (_active) _receive(typed); });
                    return 1;
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        private static HotkeyModifiers Modifiers() =>
            (IsDown(VkControl) ? HotkeyModifiers.Ctrl : 0) | (IsDown(VkAlt) ? HotkeyModifiers.Alt : 0) |
            (IsDown(VkShift) ? HotkeyModifiers.Shift : 0);

        private static bool IsDown(int key) => (Native.GetAsyncKeyState(key) & 0x8000) != 0;
    }

    private bool Owned(Hotkey key) => owned(key);
}
