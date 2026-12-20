using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Capt.App.Platform;
using Capt.App.UI;
using Capt.Core;

namespace Capt.App.Tests;

/// <summary>
/// The Stealth Capt button on the real taskbar. It appears for about a second next to the notification area.
/// The session uses fakes, so nothing is captured or sent.
/// </summary>
public class StatusButtonWindowTests
{
    [DisplayAffinityTheory]
    [InlineData("wgc")]
    [InlineData("gdi")]
    public Task TaskbarStatusInheritsProtectionAtStartup(string backend) => UiThread.Run(async () =>
    {
        var (session, settings, _) = WindowRenderTests.CreateSession(stealth: true);
        settings.Current.ActiveProfile.AutoSendScreenshots = true;
        using var button = new StatusButton(session, settings, TimeSpan.FromMinutes(1));
        var previous = WindowPrivacy.Current.Enabled;
        StatusButtonWindow? window = null;
        var backdrop = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            Topmost = true, ShowActivated = false, Width = 100, Height = 60,
            Content = new Border { Background = Brushes.Lime }
        };
        try
        {
            await session.CaptureAsync(false);
            Assert.Equal(StealthStatus.Ready, button.Status);
            WindowPrivacy.Current.SetProtection(true);
            window = new StatusButtonWindow(button, session, () => { }) { Background = Brushes.Magenta };
            // Also exercise HWND creation on desktops where the real taskbar is hidden.
            if (!window.IsVisible) Assert.True(WindowPrivacy.Current.TryShow(window));
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var hwnd = new WindowInteropHelper(window).Handle;
            Assert.True(GetWindowDisplayAffinity(hwnd, out var affinity));
            Assert.Equal(0x11u, affinity);
            if (window.ShownFrame is not { Width: >= 20, Height: >= 20 } frame) return;

            // Keep the real, contentless Rdy window and its taskbar placement. Sample its coloured margin.
            backdrop.Show();
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var behind = new WindowInteropHelper(backdrop).Handle;
            Assert.Null(DisplayAffinity.Apply(behind, false));
            Assert.True(Native.SetWindowPos(behind, hwnd, frame.X, frame.Y, frame.Width, frame.Height, Native.SwpNoActivate));
            const int size = CaptureProbe.SampleSize;
            var area = new PixelRect(frame.X + 3, frame.Y + 3, size, size);
            await DisplayAffinityCaptureTests.AssertExternalCapture(backend, area, "00FF00", "of the protected Rdy button");
            WindowPrivacy.Current.SetProtection(false);
            await DisplayAffinityCaptureTests.AssertExternalCapture(backend, area, "FF00FF", "of the unprotected Rdy button");
        }
        finally
        {
            window?.Close();
            backdrop.Close();
            WindowPrivacy.Current.SetProtection(previous);
        }
    });

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);

    [Fact]
    public async Task ButtonSitsBeforeTheTrayKeepsFocusAndScrollsOnce()
    {
        await UiThread.Run(async () =>
        {
            if (Taskbar.Primary() is not { } taskbar) return true; // Auto-hiding or missing taskbar: nothing to show.
            var monitor = Monitors.ForWindow(taskbar.Handle)!;
            if (Desktop.HasFullScreenWindow(monitor.Bounds)) return true;

            var (session, settings, _) = WindowRenderTests.CreateSession(stealth: true);
            settings.Current.ActiveProfile.AutoSendScreenshots = true;
            settings.Current.AnswerOutput.StatusItemScrollSpeed = 96;
            using var button = new StatusButton(session, settings, TimeSpan.FromMinutes(1));
            var foreground = GetForegroundWindow();
            var menuOpened = 0;
            var window = new StatusButtonWindow(button, session, () => menuOpened++);
            try
            {
                // The taskbar is live during the scroll. Count mouse releases delivered by the desktop.
                var desktopClicks = 0;
                window.PreviewMouseUp += (_, e) =>
                {
                    if (e.ChangedButton is MouseButton.Left or MouseButton.Right) desktopClicks++;
                };
                var expected = StatusButtonPlacement.Frame(taskbar.Bounds, taskbar.NotifyArea, Desktop.Scale(monitor), 60);
                Assert.Equal(expected, window.ShownFrame);
                var handle = new WindowInteropHelper(window).Handle;
                Assert.True(GetWindowRect(handle, out var rect));
                Assert.Equal((expected.X, expected.Y, expected.Right, expected.Bottom),
                             (rect.Left, rect.Top, rect.Right, rect.Bottom));
                Assert.False(window.IsActive);
                Assert.Equal(foreground, GetForegroundWindow());
                var style = GetWindowLongPtr(handle, -20).ToInt64();
                Assert.Equal(0x08000000, style & 0x08000000); // No activation.
                Assert.Equal(0, style & 0x20);                // Clicks reach the button.
                Assert.Contains(handle, OwnWindows.ShownDuringSelection);

                Snapshot(window, "status-button-icon.png");
                // A wider button moves left and keeps its right edge.
                button.AdjustWidth(2);
                var wider = window.ShownFrame!.Value;
                Assert.Equal(expected.Right, wider.Right);
                Assert.True(wider.Width > expected.Width);

                await session.CaptureAsync(false);
                Assert.Equal(StealthStatus.Ready, session.StealthStatus);
                Assert.True(button.IsAutoStartPending);
                await Task.Delay(100);
                Snapshot(window, "status-button-ready.png");
                button.Toggle();
                Assert.NotNull(button.ScrollingText);
                await Task.Delay(1500);
                Snapshot(window, "status-button-scrolling.png");
                for (var attempt = 0; attempt < 200 && button.ScrollingText is not null; attempt++) await Task.Delay(50);
                Assert.Null(button.ScrollingText); // One pass, then the status returns.

                Assert.Equal(desktopClicks, menuOpened);
                foreach (var mouseButton in new[] { MouseButton.Left, MouseButton.Right })
                {
                    var beforeClick = menuOpened;
                    window.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, mouseButton)
                    {
                        RoutedEvent = Mouse.MouseUpEvent
                    });
                    Assert.Equal(beforeClick + 1, menuOpened);
                }

                var beforeHide = menuOpened;
                session.ToggleStealth();
                Assert.Null(window.ShownFrame);
                Assert.Equal(beforeHide, menuOpened);
            }
            finally
            {
                window.Close();
            }
            return true;
        });
    }

    private static void Snapshot(Window window, string name)
    {
        window.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(window);
        var bitmap = new RenderTargetBitmap((int)Math.Round(window.ActualWidth * dpi.DpiScaleX),
                                            (int)Math.Round(window.ActualHeight * dpi.DpiScaleY),
                                            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var folder = Path.Combine(Path.GetTempPath(), "capt-window-renders");
        Directory.CreateDirectory(folder);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name));
        encoder.Save(file);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
}
