using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Capt.Core;

namespace Capt.App.Platform;

/// <summary>
/// Ctrl+Alt hotkeys through RegisterHotKey. Windows owns each combination exclusively, like Carbon's
/// kEventHotKeyExclusive, and reports only the press. The release is detected by polling the key state,
/// so no system-wide keyboard hook is installed.
/// </summary>
internal sealed class Win32Hotkeys : IHotkeyPlatform, IDisposable
{
    private const uint ModAlt = 0x0001, ModControl = 0x0002, ModNoRepeat = 0x4000;
    private const int VkControl = 0x11, VkMenu = 0x12;

    private readonly HwndSource _window;
    private readonly Dictionary<int, int> _keys = []; // Registered id → virtual key.
    private readonly Dictionary<int, int> _held = [];  // Pressed id → virtual key, until released.
    private readonly DispatcherTimer _releaseWatch;
    private Action<int, bool>? _handler;

    public Win32Hotkeys()
    {
        // A message-only window receives WM_HOTKEY without appearing anywhere.
        _window = new HwndSource(new HwndSourceParameters("Capt hotkeys")
        {
            ParentWindow = new IntPtr(-3),
            WindowStyle = 0
        });
        _window.AddHook(WndProc);
        _releaseWatch = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(15) };
        _releaseWatch.Tick += (_, _) => CheckReleases();
    }

    /// <summary>Receives (id, pressed) for every hotkey event.</summary>
    public void SetHandler(Action<int, bool> handler) => _handler = handler;

    public bool Register(int id, ShortcutKey key)
    {
        var vk = VirtualKey(key);
        // Ctrl+Alt is AltGr. Never take a combination that types a character, such as € or ś.
        if (TypesCharacter(vk)) return false;
        if (!RegisterHotKey(_window.Handle, id, ModControl | ModAlt | ModNoRepeat, (uint)vk)) return false;
        _keys[id] = vk;
        return true;
    }

    public void Unregister(int id)
    {
        if (_keys.Remove(id)) UnregisterHotKey(_window.Handle, id);
    }

    public bool AreModifiersDown() => IsDown(VkControl) && IsDown(VkMenu);

    private IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != Native.WmHotKey) return IntPtr.Zero;
        var id = wParam.ToInt32();
        if (!_keys.TryGetValue(id, out var vk)) return IntPtr.Zero;
        handled = true;
        if (!_held.TryAdd(id, vk)) return IntPtr.Zero;
        _releaseWatch.Start();
        _handler?.Invoke(id, true);
        return IntPtr.Zero;
    }

    private void CheckReleases()
    {
        foreach (var (id, vk) in _held.ToList())
        {
            if (IsDown(vk)) continue;
            _held.Remove(id);
            // Delivered even if the id was unregistered meanwhile; GlobalShortcuts ignores stale releases.
            _handler?.Invoke(id, false);
        }
        if (_held.Count == 0) _releaseWatch.Stop();
    }

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>Whether Ctrl+Alt+<paramref name="vk"/> types a character or a dead key in any installed keyboard layout.</summary>
    internal static bool TypesCharacter(int vk)
    {
        var count = GetKeyboardLayoutList(0, null);
        if (count <= 0) return false;
        var layouts = new IntPtr[count];
        count = GetKeyboardLayoutList(count, layouts);
        for (var index = 0; index < count; index++)
            if (TypesCharacter(vk, layouts[index])) return true;
        return false;
    }

    internal static bool TypesCharacter(int vk, IntPtr layout)
    {
        const uint KeepKeyboardState = 0x4; // Leaves dead-key state untouched (Windows 10 1607 and later).
        var state = new byte[256];
        state[VkControl] = 0x80;
        state[VkMenu] = 0x80;
        var buffer = new char[8];
        var scan = MapVirtualKeyEx((uint)vk, 0, layout);
        var length = ToUnicodeEx((uint)vk, scan, state, buffer, buffer.Length, KeepKeyboardState, layout);
        if (length < 0) return true; // A dead key, such as an accent.
        // Control characters are not typed text.
        return buffer.Take(Math.Min(length, buffer.Length)).Any(character => character >= 0x20 && character != 0x7F);
    }

    private static int VirtualKey(ShortcutKey key) => key switch
    {
        ShortcutKey.Enter => 0x0D,
        ShortcutKey.Comma => 0xBC,
        ShortcutKey.Period => 0xBE,
        ShortcutKey.Minus => 0xBD,
        ShortcutKey.Equal => 0xBB,
        ShortcutKey.LeftBracket => 0xDB,
        ShortcutKey.RightBracket => 0xDD,
        ShortcutKey.Semicolon => 0xBA,
        ShortcutKey.Digit9 => 0x39,
        ShortcutKey.Digit0 => 0x30,
        ShortcutKey.Left => 0x25,
        ShortcutKey.Up => 0x26,
        ShortcutKey.Right => 0x27,
        ShortcutKey.Down => 0x28,
        _ => key.ToString()[0] // Letters: the virtual key equals the uppercase character.
    };

    public void Dispose()
    {
        _releaseWatch.Stop();
        foreach (var id in _keys.Keys.ToList()) Unregister(id);
        _window.RemoveHook(WndProc);
        _window.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr window, int id);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern int GetKeyboardLayoutList(int count, [Out] IntPtr[]? layouts);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyEx(uint code, uint mapType, IntPtr layout);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(uint vk, uint scan, byte[] state, [Out] char[] buffer, int bufferSize,
                                          uint flags, IntPtr layout);
}
