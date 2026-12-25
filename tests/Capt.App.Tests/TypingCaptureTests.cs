using System.Windows;
using System.Windows.Controls;
using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.Tests;

/// <summary>
/// The typing hook with real key events. The test window is confirmed in the foreground first, so other programs never
/// receive the keys. Run with the other capture tests while nobody uses the computer.
/// </summary>
[Collection(nameof(DesktopCaptureCollection))]
public class TypingCaptureTests
{
    private const ushort Backspace = 0x08, Enter = 0x0D, Escape = 0x1B;

    [Fact]
    public Task KeysGoToTheQuestionUntilTheHookIsRemoved() => UiThread.Run(async () =>
    {
        var box = new TextBox { AcceptsReturn = true };
        var window = new Window { Width = 320, Height = 160, Content = box, Topmost = true, ShowInTaskbar = false };
        using var hotkeys = new Win32Hotkeys();
        using var typing = new KeyboardTyping(hotkeys.Owns);
        var pressed = 0;
        hotkeys.SetHandler((_, down) => { if (down) pressed++; });
        try
        {
            window.Show();
            window.Activate();
            box.Focus();
            for (var i = 0; i < 25 && !Input.IsOwnWindowForeground(); i++) await Task.Delay(40);
            Assert.True(Input.IsOwnWindowForeground(), "The test window is not in front, so no key is sent.");
            Assert.True(hotkeys.Register(1, new Hotkey(ShortcutKey.Slash)), "Ctrl+Alt+/ is taken by another app.");

            var received = new List<TypedInput>();
            Assert.True(typing.Start(received.Add));
            Assert.Equal(TypingPause.None, typing.Pause);
            var letter = new KeyCharacters().Read(new('G', 0x22, true), false, KeyCharacters.ActiveLayout())!;
            await Input.Tap('G');
            await Input.Tap(Enter);
            await Input.Tap(Backspace);
            Input.Chord(0xBF); // Capt's own shortcut still works.
            await Task.Delay(200);
            await Input.Tap(Escape);
            Assert.Equal([new(TypedEdit.Text, letter), new(TypedEdit.NewLine), new(TypedEdit.Erase), new(TypedEdit.Cancel)],
                received.Select(input => input.Text.Length > 0 ? input with { Text = input.Text.ToLower() } : input));
            Assert.Equal("", box.Text);
            Assert.Equal(1, pressed);

            typing.Suspended = true;
            await Input.Tap('G');
            Assert.Equal(4, received.Count);
            Assert.Equal(1, box.Text.Length);

            typing.Stop();
            await Input.Tap('G');
            Assert.Equal(4, received.Count);
            Assert.Equal(2, box.Text.Length);
        }
        finally
        {
            typing.Stop();
            window.Close();
        }
    });
}
