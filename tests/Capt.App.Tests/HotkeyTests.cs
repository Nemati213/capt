using System.Runtime.InteropServices;
using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.Tests;

/// <summary>
/// Real RegisterHotKey round trip. Keystrokes are sent only after this process owns the combination,
/// so Windows delivers them to the test and no other app sees them.
/// </summary>
public class HotkeyTests
{
    [Theory]
    [InlineData(ShortcutKey.Digit9, '9')]
    [InlineData(ShortcutKey.B, 'B')]
    public async Task PressAndReleaseAreReported(ShortcutKey key, char vk)
    {
        var events = await UiThread.Run(async () =>
        {
            using var hotkeys = new Win32Hotkeys();
            var received = new List<(int Id, bool Pressed)>();
            hotkeys.SetHandler((id, pressed) => received.Add((id, pressed)));
            Assert.True(hotkeys.Register(77, key), $"Ctrl+Alt+{vk} is taken by another app or reserved for AltGr.");

            try
            {
                Input.HoldChord(vk);
                await Task.Delay(100);
                Assert.Equal([(77, true)], received); // Still held.
            }
            finally { Input.ReleaseChord(vk); }
            for (var attempt = 0; attempt < 20 && received.Count < 2; attempt++) await Task.Delay(50);
            Assert.True(received.Count == 2,
                        $"async=0x{GetAsyncKeyState(vk):X} ctrl=0x{GetAsyncKeyState(0x11):X} alt=0x{GetAsyncKeyState(0x12):X}");
            return received;
        });

        Assert.Equal([(77, true), (77, false)], events);
    }

    [Fact]
    public Task ChangedModifiersHaveIndependentWindowsRegistrations() => UiThread.Run(() =>
    {
        using var first = new Win32Hotkeys();
        using var second = new Win32Hotkeys();
        var key = new Hotkey(ShortcutKey.F18, HotkeyModifiers.Shift);
        Assert.True(first.Register(1, key));
        Assert.True(second.Register(2, key with { Modifiers = HotkeyModifiers.Ctrl }));
        Assert.False(second.Register(3, key));
        first.Unregister(1);
        Assert.True(second.Register(3, key));
        return Task.CompletedTask;
    });

    [Fact]
    public async Task SecondOwnerIsRefused()
    {
        await UiThread.Run(() =>
        {
            using var first = new Win32Hotkeys();
            using var second = new Win32Hotkeys();
            Assert.True(first.Register(1, ShortcutKey.Digit0));
            Assert.False(second.Register(1, ShortcutKey.Digit0));
            first.Unregister(1);
            Assert.True(second.Register(1, ShortcutKey.Digit0));
            return Task.FromResult(true);
        });
    }

    [Fact]
    public Task RapidSendShortcutsReportEachReleaseOnce() => UiThread.Run(async () =>
    {
        using var hotkeys = new Win32Hotkeys();
        var events = new List<bool>();
        hotkeys.SetHandler((_, pressed) => events.Add(pressed));
        Assert.True(hotkeys.Register(77, ShortcutKey.G), "Ctrl+Alt+G is unavailable.");
        for (var i = 0; i < 3; i++)
        {
            try { Input.HoldChord('G'); }
            finally { Input.ReleaseChord('G'); }
            await Task.Delay(100);
        }
        Assert.Equal([true, false, true, false, true, false], events);
    });

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
