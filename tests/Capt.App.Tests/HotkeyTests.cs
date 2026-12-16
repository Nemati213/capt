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
                SendChord(vk, holdMilliseconds: 0);
                await Task.Delay(100);
                Assert.Equal([(77, true)], received); // Still held.
            }
            finally { ReleaseChord(vk); }
            for (var attempt = 0; attempt < 20 && received.Count < 2; attempt++) await Task.Delay(50);
            Assert.True(received.Count == 2,
                        $"async=0x{GetAsyncKeyState(vk):X} ctrl=0x{GetAsyncKeyState(0x11):X} alt=0x{GetAsyncKeyState(0x12):X}");
            return received;
        });

        Assert.Equal([(77, true), (77, false)], events);
    }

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

    private const ushort VkControl = 0x11, VkMenu = 0x12;
    private const uint KeyUp = 0x0002;

    private static void SendChord(ushort key, int holdMilliseconds)
    {
        Send(VkControl, 0);
        Send(VkMenu, 0);
        Send(key, 0);
        if (holdMilliseconds > 0) Thread.Sleep(holdMilliseconds);
    }

    private static void ReleaseChord(ushort key)
    {
        Send(key, KeyUp);
        Send(VkMenu, KeyUp);
        Send(VkControl, KeyUp);
    }

    private static void Send(ushort key, uint flags)
    {
        var input = new INPUT { Type = 1, Keyboard = new KEYBDINPUT { Key = key, Flags = flags } };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct INPUT
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public KEYBDINPUT Keyboard;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);
}
