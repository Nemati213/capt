using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Capt.App.Capture;
using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.Tests;

/// <summary>
/// Runs against the real desktop. The picker tests move the real mouse briefly,
/// and only after confirming that a Capt selection window is under the pointer.
/// </summary>
public class CaptureTests
{
    private static MonitorDescriptor Primary => Monitors.All().Single(monitor => monitor.IsPrimary);

    [Fact]
    public async Task FullScreenIsPrimaryDisplayScaledToLimit()
    {
        var shot = await UiThread.Run(() => new GdiScreenCapture().TakeScreenshotAsync(null));

        var expected = CaptureGeometry.ScaleToFit(Primary.Bounds.Width, Primary.Bounds.Height, 2400);
        Assert.Equal(expected, (shot.Width, shot.Height));
        var decoded = Decode(shot.Jpeg);
        Assert.Equal(expected, (decoded.PixelWidth, decoded.PixelHeight));
    }

    [Fact]
    public async Task OwnWindowsAreLeftOutOfTheScreenshotAndComeBack()
    {
        var (shot, cloakedAfter, visibleAfter) = await UiThread.Run(async () =>
        {
            var bounds = Primary.WorkArea;
            var window = new Window
            {
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                Background = new SolidColorBrush(Color.FromRgb(255, 0, 255)),
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                Width = 50,
                Height = 50
            };
            window.Show();
            var handle = new WindowInteropHelper(window).Handle;
            var area = new PixelRect(bounds.X + bounds.Width / 2 - 100, bounds.Y + bounds.Height / 2 - 100, 200, 200);
            Native.SetWindowPos(handle, Native.HwndTopmost, area.X, area.Y, area.Width, area.Height, Native.SwpNoActivate);
            await Task.Delay(300);

            var shot = await new GdiScreenCapture().TakeScreenshotAsync(new CaptureRegion(Primary.Id, area));
            DwmGetWindowAttribute(handle, 14, out var cloaked, sizeof(int));
            var visible = Native.IsWindowVisible(handle);
            window.Close();
            return (shot, cloaked, visible);
        });

        Assert.Equal((200, 200), (shot.Width, shot.Height));
        Assert.True(MagentaShare(Decode(shot.Jpeg)) < 0.05, "Capt's own window appeared in the screenshot.");
        Assert.Equal(0, cloakedAfter);
        Assert.True(visibleAfter);
    }

    [Fact]
    public async Task DragSelectsRegionOnDisplayUnderPointer()
    {
        var primary = Primary;
        var start = (X: primary.Bounds.X + primary.Bounds.Width / 3, Y: primary.Bounds.Y + primary.Bounds.Height / 3);
        var end = (X: start.X + 240, Y: start.Y + 160);
        var original = Input.Cursor;
        Input.MoveTo(start.X, start.Y);
        var drags = new List<bool>();
        try
        {
            var picking = UiThread.Run(() => new RegionPicker().SelectAsync(false, drags.Add));
            Assert.True(await WaitForPicker(start.X, start.Y), "Selection window did not cover the pointer.");

            await Input.Drag(start.X, start.Y, end.X, end.Y);
            var region = await picking.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.NotNull(region);
            Assert.Equal(primary.Id, region.MonitorId);
            Assert.Equal(new PixelRect(start.X, start.Y, 240, 160), region.Bounds);
            Assert.Empty(drags); // Drag events are reported only in stealth mode.
        }
        finally
        {
            await CloseLeftoverPicker();
            Input.MoveTo(original.X, original.Y);
        }
    }

    [Fact]
    public async Task StealthReportsDraggingAndClickResetsToWaiting()
    {
        var primary = Primary;
        var start = (X: primary.Bounds.X + primary.Bounds.Width / 2, Y: primary.Bounds.Y + primary.Bounds.Height / 2);
        var original = Input.Cursor;
        Input.MoveTo(start.X, start.Y);
        var drags = new List<bool>();
        try
        {
            var picking = UiThread.Run(() => new RegionPicker().SelectAsync(true, drags.Add));
            Assert.True(await WaitForPicker(start.X, start.Y), "Selection window did not cover the pointer.");

            await Input.Drag(start.X, start.Y, start.X + 1, start.Y + 1); // Too small: back to waiting.
            Assert.False(picking.IsCompleted);
            await Input.Drag(start.X, start.Y, start.X + 100, start.Y + 80);
            var region = await picking.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(new PixelRect(start.X, start.Y, 100, 80), region?.Bounds);
            Assert.Equal([true, false, true], drags);
        }
        finally
        {
            await CloseLeftoverPicker();
            Input.MoveTo(original.X, original.Y);
        }
    }

    [Theory]
    [InlineData(false, "escape")]
    [InlineData(true, "escape")]
    [InlineData(false, "right")]
    [InlineData(true, "right")]
    public async Task EscapeAndRightClickCancel(bool stealth, string how)
    {
        var primary = Primary;
        var point = (X: primary.Bounds.X + primary.Bounds.Width / 2, Y: primary.Bounds.Y + primary.Bounds.Height / 2);
        var original = Input.Cursor;
        Input.MoveTo(point.X, point.Y);
        try
        {
            var picking = UiThread.Run(() => !stealth && how == "escape"
                ? PickWithShortcutAsync()
                : new RegionPicker().SelectAsync(stealth, _ => { }));
            Assert.True(await WaitForPicker(point.X, point.Y), "Selection window did not cover the pointer.");

            if (how == "escape" && !stealth)
            {
                // Esc reaches the picker only through focus. Never send it to another app.
                Assert.True(Input.IsOwnWindowForeground(), "Selection window did not take focus.");
            }
            if (how == "escape") await Input.PressEscape();
            else await Input.RightClick(point.X, point.Y);

            Assert.Null(await picking.WaitAsync(TimeSpan.FromSeconds(5)));
            await Task.Delay(200);
            Assert.False(Input.IsOwnWindowAt(point.X, point.Y), "Selection window stayed open.");
        }
        finally
        {
            await CloseLeftoverPicker();
            Input.MoveTo(original.X, original.Y);
        }
    }

    [Fact]
    public async Task HidingContentCancelsSelection()
    {
        var center = (X: Primary.Bounds.X + Primary.Bounds.Width / 2, Y: Primary.Bounds.Y + Primary.Bounds.Height / 2);
        var picking = UiThread.Run(() => new RegionPicker().SelectAsync(true, _ => { }));
        try
        {
            Assert.True(await WaitForPicker(center.X, center.Y), "Selection window did not cover the display.");
            await UiThread.Run(() =>
            {
                WindowPrivacy.Current.Hide();
                return Task.CompletedTask;
            });
            Assert.Null(await picking.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(Input.IsOwnWindowAt(center.X, center.Y), "Selection window stayed open.");
        }
        finally
        {
            await UiThread.Run(() => Task.FromResult(WindowPrivacy.Current.Resume()));
        }
    }

    /// <summary>Protection is off, so the test can see what the user sees.</summary>
    [Fact]
    public async Task SelectionIsClearWithBorderWhileTheRestIsDimmedAndTheScreenshotIsClean()
    {
        var display = Primary.Bounds;
        var area = new PixelRect(display.X + display.Width / 2 - 300, display.Y + display.Height / 2 - 200, 600, 400);
        var start = (X: area.X + 100, Y: area.Y + 100);
        var original = Input.Cursor;
        var protection = WindowPrivacy.Current.Enabled;
        Window? backdrop = null;
        try
        {
            var picking = await UiThread.Run(async () =>
            {
                WindowPrivacy.Current.SetProtection(false);
                backdrop = new Window
                {
                    WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Topmost = true,
                    Background = new SolidColorBrush(Color.FromRgb(200, 100, 0)), ShowInTaskbar = false, ShowActivated = false
                };
                backdrop.Show();
                var handle = new WindowInteropHelper(backdrop).Handle;
                Native.SetWindowPos(handle, Native.HwndTopmost, area.X, area.Y, area.Width, area.Height, Native.SwpNoActivate);
                await Task.Delay(300);
                Input.MoveTo(start.X, start.Y);
                // The picker hides Capt's own windows. Bring the backdrop back to look through the selection.
                var pick = new RegionPicker().SelectAsync(false, _ => { });
                var cloak = 0;
                Native.DwmSetWindowAttribute(handle, Native.DwmCloak, ref cloak, sizeof(int));
                return new { Task = pick };
            });
            Assert.True(await WaitForPicker(start.X, start.Y), "Selection window did not cover the pointer.");

            var dimmed = (R: 200 * 140 / 255, G: 100 * 140 / 255);
            await Input.HoldDrag(start.X, start.Y, start.X + 300, start.Y + 200);
            AssertColor(dimmed.R, dimmed.G, 0, start.X - 20, start.Y - 20);
            AssertColor(200, 100, 0, start.X + 150, start.Y + 100);
            Assert.True(ScreenColor(start.X, start.Y + 100).B > 80, "The left border is missing.");
            // Moving back must dim the released part and leave no old border.
            await Input.HoldMove(start.X + 150, start.Y + 120);
            AssertColor(dimmed.R, dimmed.G, 0, start.X + 250, start.Y + 100);
            AssertColor(dimmed.R, dimmed.G, 0, start.X + 299, start.Y + 150);
            AssertColor(200, 100, 0, start.X + 100, start.Y + 60);
            Input.ReleaseLeft();

            var region = await picking.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new PixelRect(start.X, start.Y, 150, 120), region?.Bounds);
            // Checked at once: the dimming must be gone before the first screenshot can start.
            AssertColor(200, 100, 0, start.X - 20, start.Y - 20);
        }
        finally
        {
            Input.ReleaseLeft();
            await CloseLeftoverPicker();
            await UiThread.Run(() =>
            {
                backdrop?.Close();
                WindowPrivacy.Current.SetProtection(protection);
                return Task.CompletedTask;
            });
            Input.MoveTo(original.X, original.Y);
        }
    }

    private static void AssertColor(int red, int green, int blue, int x, int y)
    {
        var color = ScreenColor(x, y);
        Assert.True(Math.Abs(color.R - red) < 8 && Math.Abs(color.G - green) < 8 && Math.Abs(color.B - blue) < 8,
                    $"Expected {red},{green},{blue} at {x},{y}, got {color.R},{color.G},{color.B}.");
    }

    private static (int R, int G, int B) ScreenColor(int x, int y)
    {
        var screen = Native.GetDC(IntPtr.Zero);
        try
        {
            var color = GetPixel(screen, x, y);
            return ((int)(color & 0xFF), (int)(color >> 8 & 0xFF), (int)(color >> 16 & 0xFF));
        }
        finally { Native.ReleaseDC(IntPtr.Zero, screen); }
    }

    [DllImport("gdi32.dll")]
    private static extern uint GetPixel(IntPtr hdc, int x, int y);

    // Windows can deny foreground activation to a background test runner. Open the picker
    // from a real registered hotkey release, as Capt does when another app has focus.
    private static async Task<CaptureRegion?> PickWithShortcutAsync()
    {
        using var hotkeys = new Win32Hotkeys();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hotkeys.SetHandler((_, pressed) => { if (!pressed) released.TrySetResult(); });
        Assert.True(hotkeys.Register(1, ShortcutKey.R), "Ctrl+Alt+R is unavailable.");
        try { Input.HoldChord('R'); }
        finally { Input.ReleaseChord('R'); }
        await released.Task.WaitAsync(TimeSpan.FromSeconds(2));
        return await new RegionPicker().SelectAsync(false, _ => { });
    }

    private static async Task<bool> WaitForPicker(int x, int y)
    {
        // The first WPF window in a fresh process can take a while to appear.
        for (var attempt = 0; attempt < 30; attempt++)
        {
            await Task.Delay(100);
            if (Input.IsOwnWindowAt(x, y)) break;
        }
        await Task.Delay(150);
        return Input.IsOwnWindowAt(x, y);
    }

    /// <summary>After a failed test, cancels a picker that is still open so it cannot break the next test.</summary>
    private static async Task CloseLeftoverPicker()
    {
        var (x, y) = Input.Cursor;
        for (var attempt = 0; attempt < 3 && Input.IsOwnWindowAt(x, y); attempt++)
        {
            await Input.RightClick(x, y);
            await Task.Delay(200);
        }
    }

    private static BitmapSource Decode(byte[] jpeg)
    {
        var decoder = new JpegBitmapDecoder(new MemoryStream(jpeg), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        return decoder.Frames[0];
    }

    private static double MagentaShare(BitmapSource image)
    {
        var converted = new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0);
        var pixels = new byte[converted.PixelWidth * converted.PixelHeight * 4];
        converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
        var magenta = 0;
        for (var i = 0; i < pixels.Length; i += 4)
            if (pixels[i] > 200 && pixels[i + 1] < 60 && pixels[i + 2] > 200) magenta++;
        return magenta / (pixels.Length / 4.0);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
}
