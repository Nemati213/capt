using System.Runtime.InteropServices;
using Capt.Core;

namespace Capt.App.Platform;

internal enum TypedEdit { Text, NewLine, Erase, EraseWord, Cancel }

/// <summary>One change of the typed question.</summary>
internal readonly record struct TypedInput(TypedEdit Edit, string Text = "");

/// <param name="WasDown">The key was already held before this event, as Windows sees it.</param>
internal readonly record struct KeyStroke(int Key, uint Scan, bool Down, HotkeyModifiers Modifiers = HotkeyModifiers.None,
                                          bool Windows = false, bool WasDown = false);

/// <summary>
/// Decides which keys belong to the typed question. Typing, navigation and Ctrl combinations never reach the active
/// program. Capt shortcuts, Alt and Windows combinations, layout switching and media keys keep working.
/// </summary>
/// <param name="owned">Whether Capt registered this combination.</param>
/// <param name="characters">The text a key types, empty for a dead key and null when it types nothing.</param>
internal sealed class TypingKeys(Func<Hotkey, bool> owned, Func<KeyStroke, string?> characters)
{
    private const int Back = 0x08, Enter = 0x0D, Escape = 0x1B;
    // The program never saw these keys go down, so it must not see them go up either.
    private readonly HashSet<int> _taken = [];

    /// <summary>Returns whether the active program must not see this key.</summary>
    public bool Take(KeyStroke stroke, bool paused, out TypedInput? input)
    {
        input = null;
        if (!stroke.Down)
        {
            if (!_taken.Remove(stroke.Key)) return false;
            // Cancel on release: some pages close a dialog when Esc comes up.
            if (stroke.Key == Escape) input = new(TypedEdit.Cancel);
            return true;
        }
        if (paused || stroke.Windows || !IsTypingKey(stroke.Key)) return false;
        // A key held since before the typing began repeats in the program that received it.
        if (stroke.WasDown && !_taken.Contains(stroke.Key)) return false;
        if (owned(new((ShortcutKey)stroke.Key, stroke.Modifiers))) return false;

        var ctrl = stroke.Modifiers.HasFlag(HotkeyModifiers.Ctrl);
        if (stroke.Modifiers.HasFlag(HotkeyModifiers.Alt))
        {
            // Ctrl+Alt is also AltGr, which types characters on many layouts.
            if (!ctrl || characters(stroke) is not { } text) return false;
            input = Typed(text);
        }
        else if (ctrl)
        {
            // Ctrl+Esc and Ctrl+Shift+Esc belong to Windows.
            if (stroke.Key == Escape) return false;
            if (stroke.Key == Back) input = new(TypedEdit.EraseWord);
        }
        else input = stroke.Key switch
        {
            Back => new(TypedEdit.Erase),
            Enter => new(TypedEdit.NewLine),
            Escape => null,
            _ => Typed(characters(stroke))
        };
        _taken.Add(stroke.Key);
        return true;
    }

    private static TypedInput? Typed(string? text) => string.IsNullOrEmpty(text) ? null : new(TypedEdit.Text, text);

    /// <summary>Letters, digits, punctuation, navigation and function keys. Modifiers, locks and media keys are not.</summary>
    private static bool IsTypingKey(int key) => key is 0x08 or 0x09 or 0x0C or 0x0D or 0x1B
        or >= 0x20 and <= 0x5A and not 0x2C or 0x5D or >= 0x60 and <= 0x87
        or >= 0xBA and <= 0xC2 or >= 0xDB and <= 0xDF or 0xE2 or KeyCharacters.Packet;
}

/// <summary>Turns a key into the text it types on a keyboard layout.</summary>
internal sealed class KeyCharacters
{
    /// <summary>A character sent by a program, such as the touch keyboard. The scan code holds it.</summary>
    public const int Packet = 0xE7;
    private const int Shift = 0x10, Ctrl = 0x11, Alt = 0x12, CapsLock = 0x14, Space = 0x20;
    private readonly char[] _buffer = new char[16];
    private IntPtr _deadLayout;

    public string? Read(KeyStroke stroke, bool capsLock, IntPtr layout)
    {
        if (stroke.Key == Packet) return Printable([(char)stroke.Scan]);
        var state = new byte[256];
        if (stroke.Modifiers.HasFlag(HotkeyModifiers.Shift)) state[Shift] = 0x80;
        if (stroke.Modifiers.HasFlag(HotkeyModifiers.CtrlAlt)) state[Ctrl] = state[Alt] = 0x80;
        if (capsLock) state[CapsLock] = 1;
        // Windows itself joins a dead key with the next letter, because nothing else is typed meanwhile.
        var length = Native.ToUnicodeEx((uint)stroke.Key, stroke.Scan, state, _buffer, _buffer.Length, 0, layout);
        _deadLayout = length < 0 ? layout : IntPtr.Zero;
        return length < 0 ? "" : Printable(_buffer.AsSpan(0, Math.Min(length, _buffer.Length)));
    }

    /// <summary>Drops an unfinished dead key, so the accent does not land in the active program.</summary>
    public void Reset()
    {
        if (_deadLayout == IntPtr.Zero) return;
        Native.ToUnicodeEx(Space, 0, new byte[256], _buffer, _buffer.Length, 0, _deadLayout);
        _deadLayout = IntPtr.Zero;
    }

    private static string? Printable(ReadOnlySpan<char> text)
    {
        var result = "";
        foreach (var character in text)
            if (character >= ' ' && character != 0x7F) result += character;
        return result.Length > 0 ? result : null;
    }

    /// <summary>The layout of the window that has the keyboard. Each program can have its own.</summary>
    public static IntPtr ActiveLayout()
    {
        var info = new Native.GuiThread { Size = Marshal.SizeOf<Native.GuiThread>() };
        // A Store app is framed by a window of another process, so ask about the focused window first.
        var window = Native.GetGUIThreadInfo(0, ref info) && info.Focus != IntPtr.Zero ? info.Focus : Native.GetForegroundWindow();
        return Native.GetKeyboardLayout(Native.GetWindowThreadProcessId(window, out _));
    }
}
