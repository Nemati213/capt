using System.Windows;
using System.Windows.Interop;
using Capt.App.Platform;
using Capt.App.UI;
using Capt.Core;

namespace Capt.App.Tests;

public class WindowPlacementTests
{
    [Theory]
    [InlineData(96, 0, 1920, 1040)]
    [InlineData(144, -2560, 2560, 1370)]
    public void RestoresWholeAnswerWithinSelectedDisplay(int dpi, int x, int width, int height)
    {
        var area = new PixelRect(x, 60, width, height);
        var frame = new PixelRect(area.Right - 20, area.Bottom - 10, 420 * dpi / 96, 280 * dpi / 96);
        var fit = WindowPlacement.Fit(frame, area);
        Assert.Equal(new PixelRect(area.Right - frame.Width, area.Bottom - frame.Height, frame.Width, frame.Height), fit);
        Assert.Equal(fit, WindowPlacement.Fit(fit, area));
        Assert.Equal(area, WindowPlacement.Fit(new PixelRect(x - 100, 0, 5120, 2880), area));
    }

    [Fact]
    public async Task RestoresNativeWindowOnAvailableDisplay()
    {
        await UiThread.Run(() =>
        {
            var window = new Window { Width = 420, Height = 280 };
            var handle = new WindowInteropHelper(window).EnsureHandle();
            try
            {
                var monitor = Assert.Single(Monitors.All(), display => display.IsPrimary);
                var area = monitor.WorkArea;
                Assert.True(Native.SetWindowPos(handle, IntPtr.Zero, area.X, area.Bottom - 12, 420, 280,
                    Native.SwpNoZOrder | Native.SwpNoActivate));
                var selected = Monitors.ForWindow(handle)!.WorkArea;
                WindowPlacement.FitToWorkArea(window);
                Assert.True(Native.GetWindowRect(handle, out var rect));
                Assert.InRange(rect.Top, selected.Y, selected.Bottom - 1);
                Assert.InRange(rect.Left, selected.X, selected.Right - 1);
                Assert.InRange(rect.Bottom, rect.Top + 1, selected.Bottom);
                Assert.InRange(rect.Right, rect.Left + 1, selected.Right);
            }
            finally
            {
                window.Close();
            }
            return Task.CompletedTask;
        });
    }
}
