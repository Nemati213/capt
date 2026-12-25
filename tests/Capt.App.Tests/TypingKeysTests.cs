using System.Diagnostics;
using System.Runtime.InteropServices;
using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.Tests;

/// <summary>Which keys the typed question takes. No hook is installed and no key is sent.</summary>
public class TypingKeysTests
{
    private const int Russian = 0x0419, EnglishUs = 0x0409;
    private const HotkeyModifiers Ctrl = HotkeyModifiers.Ctrl, Alt = HotkeyModifiers.Alt, Shift = HotkeyModifiers.Shift;
    private static readonly Hotkey Send = new(ShortcutKey.Slash);

    private static TypingKeys Keys(Func<KeyStroke, string?>? characters = null) => new(
        key => key == Send || key == new Hotkey(ShortcutKey.F8, HotkeyModifiers.None) || key == new Hotkey(ShortcutKey.C, Ctrl),
        characters ?? (stroke => stroke.Key is >= 'A' and <= 'Z' && (stroke.Modifiers & HotkeyModifiers.CtrlAlt) == 0
            ? ((char)stroke.Key).ToString() : null));

    private static (bool Taken, TypedInput? Input) Press(TypingKeys keys, int key, HotkeyModifiers modifiers = 0,
        bool windows = false, bool wasDown = false, bool paused = false)
    {
        var taken = keys.Take(new(key, 0, true, modifiers, windows, wasDown), paused, out var input);
        return (taken, input);
    }

    private static (bool Taken, TypedInput? Input) Release(TypingKeys keys, int key)
    {
        var taken = keys.Take(new(key, 0, false), false, out var input);
        return (taken, input);
    }

    [Fact]
    public void TypingAndEditingNeverReachTheProgram()
    {
        var keys = Keys();
        Assert.Equal((true, new TypedInput(TypedEdit.Text, "A")), Press(keys, 'A'));
        Assert.Equal((true, new TypedInput(TypedEdit.Text, "A")), Press(keys, 'A')); // Auto-repeat.
        Assert.Equal((true, (TypedInput?)null), Release(keys, 'A'));
        Assert.Equal((false, (TypedInput?)null), Release(keys, 'A'));
        Assert.Equal((true, new TypedInput(TypedEdit.NewLine)), Press(keys, 0x0D));
        Assert.Equal((true, new TypedInput(TypedEdit.Erase)), Press(keys, 0x08));
        Assert.Equal((true, new TypedInput(TypedEdit.EraseWord)), Press(keys, 0x08, Ctrl));
        // Tab, Page Up, arrows, Delete, F5 and Ctrl+V would act in the program behind the text.
        foreach (var (key, modifiers) in new (int, HotkeyModifiers)[] { (0x09, 0), (0x21, 0), (0x25, 0), (0x2E, 0), (0x74, 0), ('V', Ctrl), (0x0D, Ctrl) })
            Assert.Equal((true, (TypedInput?)null), Press(keys, key, modifiers));
    }

    [Fact]
    public void EscapeCancelsOnReleaseSoThePageNeverSeesIt()
    {
        var keys = Keys();
        Assert.Equal((true, (TypedInput?)null), Press(keys, 0x1B));
        Assert.Equal((true, new TypedInput(TypedEdit.Cancel)), Release(keys, 0x1B));
        Assert.False(Press(keys, 0x1B, Ctrl).Taken);
        Assert.False(Press(keys, 0x1B, Ctrl | Shift).Taken);
        Assert.False(Release(keys, 0x1B).Taken);
    }

    [Fact]
    public void ShortcutsSystemKeysAndHeldKeysPass()
    {
        var keys = Keys();
        Assert.False(Press(keys, (int)Send.Key, Send.Modifiers).Taken);
        Assert.False(Press(keys, 0x77).Taken); // F8 belongs to Capt here.
        Assert.False(Press(keys, 'C', Ctrl).Taken);
        Assert.False(Press(keys, 'D', HotkeyModifiers.CtrlAlt).Taken); // Someone else's global shortcut.
        Assert.False(Press(keys, 0x09, Alt).Taken); // Alt+Tab.
        Assert.False(Press(keys, 0x20, windows: true).Taken); // Win+Space switches the layout.
        // Shift, Ctrl, Alt, left Shift, Win, Caps Lock, Print Screen, volume and play.
        foreach (var key in new[] { 0x10, 0x11, 0x12, 0xA0, 0x5B, 0x14, 0x2C, 0xAF, 0xB3 })
        {
            Assert.False(Press(keys, key).Taken);
            Assert.False(Press(keys, key, Ctrl).Taken);
        }
        Assert.False(Press(keys, 'W', wasDown: true).Taken);
        Assert.False(Release(keys, 'W').Taken);
    }

    [Fact]
    public void PauseLeavesNewKeysToTheWindowButFinishesTakenOnes()
    {
        var keys = Keys();
        Assert.True(Press(keys, 'A').Taken);
        Assert.False(Press(keys, 'B', paused: true).Taken);
        Assert.True(Release(keys, 'A').Taken);
        Assert.False(Release(keys, 'B').Taken);
    }

    [Fact]
    public void AltGrTypesAndDeadKeyWaits()
    {
        var keys = Keys(stroke => stroke.Key == 'E' ? "€" : "");
        Assert.Equal((true, new TypedInput(TypedEdit.Text, "€")), Press(keys, 'E', HotkeyModifiers.CtrlAlt));
        Assert.Equal((true, (TypedInput?)null), Press(keys, 0xDE));
    }

    /// <summary>Uses layouts installed on this machine and never loads one.</summary>
    [Fact]
    public void KeysFollowTheLayoutShiftAndCapsLock()
    {
        var characters = new KeyCharacters();
        if (Installed(EnglishUs) is { } english)
        {
            Assert.Equal("a", characters.Read(new('A', 0x1E, true), false, english));
            Assert.Equal("A", characters.Read(new('A', 0x1E, true, Shift), false, english));
            Assert.Equal("A", characters.Read(new('A', 0x1E, true), true, english));
            Assert.Equal("?", characters.Read(new(0xBF, 0x35, true, Shift), false, english));
            Assert.Null(characters.Read(new(0x70, 0x3B, true), false, english)); // F1.
            Assert.Null(characters.Read(new(0x09, 0x0F, true), false, english)); // Tab.
            Assert.Null(characters.Read(new(0xBF, 0x35, true, HotkeyModifiers.CtrlAlt), false, english));
        }
        if (Installed(Russian) is { } russian)
        {
            Assert.Equal("ф", characters.Read(new('A', 0x1E, true), false, russian));
            Assert.Equal("Ё", characters.Read(new(0xC0, 0x29, true, Shift), false, russian));
            Assert.Equal(",", characters.Read(new(0xBF, 0x35, true, Shift), false, russian));
            Assert.Equal("₽", characters.Read(new('8', 0x09, true, HotkeyModifiers.CtrlAlt), false, russian));
        }
        Assert.Equal("ж", characters.Read(new(KeyCharacters.Packet, 'ж', true), false, 0));
    }

    [Fact]
    public void ProgramsWithHigherRightsAreRecognized()
    {
        Assert.False(Desktop.HasHigherRights(0));
        Assert.False(Desktop.HasHigherRights((uint)Environment.ProcessId));
        // The logon process always runs as the system.
        Assert.True(Desktop.HasHigherRights((uint)Process.GetProcessesByName("winlogon")[0].Id));
        var explorer = Process.GetProcessesByName("explorer").FirstOrDefault();
        if (explorer is not null) Assert.False(Desktop.HasHigherRights((uint)explorer.Id));
    }

    private static IntPtr? Installed(int language)
    {
        var layouts = new IntPtr[GetKeyboardLayoutList(0, null)];
        GetKeyboardLayoutList(layouts.Length, layouts);
        return layouts.Where(layout => (layout.ToInt64() & 0xFFFF) == language).Select(layout => (IntPtr?)layout).FirstOrDefault();
    }

    [DllImport("user32.dll")]
    private static extern int GetKeyboardLayoutList(int count, [Out] IntPtr[]? layouts);
}
