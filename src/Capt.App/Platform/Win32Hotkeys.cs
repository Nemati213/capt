using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Capt.Core;

namespace Capt.App.Platform;

/// <summary>
/// Global hotkeys through RegisterHotKey. Windows owns each combination exclusively, like Carbon's
/// kEventHotKeyExclusive, and reports only the press. The release is detected by polling the key state,
/// so no system-wide keyboard hook is installed.
/// </summary>
internal sealed class Win32Hotkeys : IHotkeyPlatform, IDisposable
{
    private const uint ModNoRepeat = 0x4000;
    private const int VkControl = 0x11, VkMenu = 0x12;

    private readonly HwndSource _window;
    private readonly Dictionary<int, Hotkey> _keys = []; // Registered id → combination.
    // Replaced as a whole, because the typing hook reads it from its own thread.
    private volatile Hotkey[] _registered = [];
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

    public bool Register(int id, ShortcutKey key) => Register(id, new Hotkey(key));

    public bool Register(int id, Hotkey key)
    {
        if (!key.IsValid || TypesCharacter(key)) return false;
        var vk = (int)key.Key;
        if (!RegisterHotKey(_window.Handle, id, (uint)key.Modifiers | ModNoRepeat, (uint)vk)) return false;
        _keys[id] = key;
        _registered = [.. _keys.Values];
        return true;
    }

    public void Unregister(int id)
    {
        _held.Remove(id);
        if (!_keys.Remove(id)) return;
        UnregisterHotKey(_window.Handle, id);
        _registered = [.. _keys.Values];
    }

    /// <summary>Whether Capt holds this combination. Safe to call from any thread.</summary>
    public bool Owns(Hotkey key) => Array.IndexOf(_registered, key) >= 0;

    public bool AreModifiersDown(HotkeyModifiers modifiers) =>
        (!modifiers.HasFlag(HotkeyModifiers.Ctrl) || IsDown(VkControl)) &&
        (!modifiers.HasFlag(HotkeyModifiers.Alt) || IsDown(VkMenu)) &&
        (!modifiers.HasFlag(HotkeyModifiers.Shift) || IsDown(0x10));

    /// <summary>Whether every key of the combination is still down.</summary>
    public bool IsHeld(Hotkey key) => IsDown((int)key.Key) && AreModifiersDown(key.Modifiers);

    private IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != Native.WmHotKey) return IntPtr.Zero;
        var id = wParam.ToInt32();
        if (!_keys.TryGetValue(id, out var key)) return IntPtr.Zero;
        handled = true;
        if (!_held.TryAdd(id, (int)key.Key)) return IntPtr.Zero;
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
            _handler?.Invoke(id, false);
        }
        if (_held.Count == 0) _releaseWatch.Stop();
    }

    private static bool IsDown(int vk) => (Native.GetAsyncKeyState(vk) & 0x8000) != 0;

    // Do not steal text input through AltGr, including its shifted layer.
    internal static bool TypesCharacter(Hotkey key)
    {
        if (!key.Modifiers.HasFlag(HotkeyModifiers.CtrlAlt)) return false;
        var count = GetKeyboardLayoutList(0, null);
        if (count <= 0) return false;
        var layouts = new IntPtr[count];
        count = GetKeyboardLayoutList(count, layouts);
        for (var index = 0; index < count; index++)
            if (TypesCharacter((int)key.Key, layouts[index], key.Modifiers.HasFlag(HotkeyModifiers.Shift))) return true;
        return false;
    }

    internal static bool TypesCharacter(int vk, IntPtr layout, bool shift = false)
    {
        const uint KeepKeyboardState = 0x4; // Leaves dead-key state untouched (Windows 10 1607 and later).
        var state = new byte[256];
        if (shift) state[0x10] = 0x80;
        state[VkControl] = 0x80;
        state[VkMenu] = 0x80;
        var buffer = new char[8];
        var scan = MapVirtualKeyEx((uint)vk, 0, layout);
        var length = Native.ToUnicodeEx((uint)vk, scan, state, buffer, buffer.Length, KeepKeyboardState, layout);
        if (length < 0) return true; // A dead key, such as an accent.
        // Control characters are not typed text.
        return buffer.Take(Math.Min(length, buffer.Length)).Any(character => character >= 0x20 && character != 0x7F);
    }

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
    private static extern int GetKeyboardLayoutList(int count, [Out] IntPtr[]? layouts);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyEx(uint code, uint mapType, IntPtr layout);
}
