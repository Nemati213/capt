using System.Runtime.InteropServices;
using Capt.App.Platform;

namespace Capt.App.Tests;

/// <summary>
/// Checks AltGr detection against the keyboard layouts installed on this machine.
/// Layouts are only read, never loaded, so the user's input list stays as it is.
/// </summary>
public class AltGrTests
{
    private const int Russian = 0x0419, EnglishUs = 0x0409;

    [Fact]
    public void RussianAltGr8TypesRouble()
    {
        if (Installed(Russian) is not { } layout) return; // Layout not installed here.
        Assert.True(Win32Hotkeys.TypesCharacter('8', layout));
        Assert.False(Win32Hotkeys.TypesCharacter('R', layout));
        Assert.False(Win32Hotkeys.TypesCharacter('B', layout));
    }

    [Fact]
    public void EnglishUsHasNoAltGrCharacters()
    {
        if (Installed(EnglishUs) is not { } layout) return;
        foreach (var vk in "ORSKTUEDBGAZXHJLPM90") Assert.False(Win32Hotkeys.TypesCharacter(vk, layout), $"Ctrl+Alt+{vk}");
        Assert.False(Win32Hotkeys.TypesCharacter(0xBC, layout)); // Comma.
        Assert.False(Win32Hotkeys.TypesCharacter(0x0D, layout)); // Enter.
    }

    /// <summary>Every default and fallback of the catalog, including Shift variants, stays free on both layouts.</summary>
    [Theory]
    [InlineData(Russian)]
    [InlineData(EnglishUs)]
    public void DefaultShortcutsTypeNoCharacters(int language)
    {
        if (Installed(language) is not { } layout) return;
        foreach (var command in Capt.Core.ShortcutCommand.All)
            foreach (var key in new[] { command.Default, command.Fallback }.OfType<Capt.Core.Hotkey>())
                Assert.False(Win32Hotkeys.TypesCharacter((int)key.Key, layout, key.Modifiers.HasFlag(Capt.Core.HotkeyModifiers.Shift)),
                    $"{key} ({command.Title}) types a character on layout 0x{language:X4}.");
    }

    private static IntPtr? Installed(int language)
    {
        var layouts = new IntPtr[GetKeyboardLayoutList(0, null)];
        GetKeyboardLayoutList(layouts.Length, layouts);
        return layouts.Where(layout => (layout.ToInt64() & 0xFFFF) == language)
                      .Select(layout => (IntPtr?)layout).FirstOrDefault();
    }

    [DllImport("user32.dll")]
    private static extern int GetKeyboardLayoutList(int count, [Out] IntPtr[]? layouts);
}
