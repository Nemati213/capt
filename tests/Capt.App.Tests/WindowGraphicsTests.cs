using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Capt.App.Platform;
using Capt.App.UI;

namespace Capt.App.Tests;

public class WindowGraphicsTests
{
    private const int WmShowWindow = 0x18, WmPaint = 0x0F;
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(600);
    /// <summary>The first frame of an open window takes 100 ms, the last one of a hidden window 500 ms.</summary>
    private static readonly TimeSpan Started = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan Released = Delay + TimeSpan.FromMilliseconds(900);

    [Fact]
    public Task CardStartsBehindTheFirstOpenWindowAndStopsAfterTheLastOneCloses() => Check(async (first, second, shown) =>
    {
        Assert.Equal(RenderMode.SoftwareOnly, RenderOptions.ProcessRenderMode);
        Assert.True(WindowPrivacy.Current.TryShow(first), WindowPrivacy.Current.Failure);
        // Starting the card can take a second, so the window must be on the screen before that.
        Assert.True(Native.IsWindowVisible(Handle(first)));
        Assert.Equal(RenderMode.SoftwareOnly, RenderOptions.ProcessRenderMode);
        // A window that nothing repaints would stay without the card until the first click.
        var repainted = false;
        Listen(first, (message, _) => repainted |= message == WmPaint && RenderOptions.ProcessRenderMode == RenderMode.Default);
        await Task.Delay(Started);
        Assert.Equal(RenderMode.Default, RenderOptions.ProcessRenderMode);
        Assert.True(repainted);
        Assert.True(WindowPrivacy.Current.TryShow(second), WindowPrivacy.Current.Failure);

        first.Close();
        await Task.Delay(Released);
        Assert.Equal(RenderMode.Default, RenderOptions.ProcessRenderMode);

        shown.Clear();
        second.Close();
        Assert.False(second.IsVisible);
        await Task.Delay(Delay / 3);
        Assert.Equal(RenderMode.Default, RenderOptions.ProcessRenderMode);
        await Task.Delay(Released);
        Assert.Equal(RenderMode.SoftwareOnly, RenderOptions.ProcessRenderMode);
        // Both windows drew one frame, including the one closed while the card was still in use, and stayed hidden.
        Assert.Equal([(second, false), (first, true), (second, true), (first, false), (second, false)], shown);
        Assert.False(Native.IsWindowVisible(Handle(first)));
        Assert.False(Native.IsWindowVisible(Handle(second)));
    });

    [Fact]
    public Task ReopeningAtAnyMomentEndsWithTheCard() => Check(async (first, second, _) =>
    {
        Assert.True(WindowPrivacy.Current.TryShow(second), WindowPrivacy.Current.Failure);
        await Task.Delay(Started);
        second.Close();
        // Before the release, in the middle of the hidden frame and right after it.
        foreach (var pause in new[] { Delay / 3, Delay + TimeSpan.FromMilliseconds(250), Released })
        {
            Assert.True(WindowPrivacy.Current.TryShow(first), WindowPrivacy.Current.Failure);
            first.Close();
            await Task.Delay(pause);
            Assert.True(WindowPrivacy.Current.TryShow(first), WindowPrivacy.Current.Failure);
            Assert.Equal(pause < Delay ? RenderMode.Default : RenderMode.SoftwareOnly, RenderOptions.ProcessRenderMode);
            await Task.Delay(Started);
            Assert.Equal(RenderMode.Default, RenderOptions.ProcessRenderMode);
            Assert.True(Native.IsWindowVisible(Handle(first)));
            // An interrupted release must not finish later.
            await Task.Delay(Released);
            Assert.Equal(RenderMode.Default, RenderOptions.ProcessRenderMode);
            Assert.True(Native.IsWindowVisible(Handle(first)));
            Assert.False(Native.IsWindowVisible(Handle(second)));
        }
    });

    [Fact]
    public Task HidingAllContentAlsoReleasesTheCard() => Check(async (first, _, _) =>
    {
        Assert.True(WindowPrivacy.Current.TryShow(first), WindowPrivacy.Current.Failure);
        await Task.Delay(Started);
        Assert.Equal(RenderMode.Default, RenderOptions.ProcessRenderMode);
        WindowPrivacy.Current.Hide();
        Assert.False(first.IsVisible);
        await Task.Delay(Released);
        Assert.Equal(RenderMode.SoftwareOnly, RenderOptions.ProcessRenderMode);
        Assert.False(Native.IsWindowVisible(Handle(first)));
    });

    [Fact]
    public Task WindowShowsItsBackgroundBeforeTheFirstFrameWithoutTheCard() => Check(async (first, _, _) =>
    {
        first.Background = new SolidColorBrush(Color.FromRgb(32, 37, 45));
        first.WindowStyle = WindowStyle.None;
        first.ResizeMode = ResizeMode.NoResize;
        // Windows discards everything drawn outside the screen, so the corner of the window has to be on it.
        var screen = Monitors.UnderCursor()!.WorkArea;
        Native.SetWindowPos(Handle(first), 0, screen.Right - 4, screen.Bottom - 4, 0, 0,
            Native.SwpNoSize | Native.SwpNoZOrder | Native.SwpNoActivate);
        // The first Show also applies the new style and draws at once. Later ones only make the window visible.
        Assert.True(WindowPrivacy.Current.TryShow(first), WindowPrivacy.Current.Failure);
        first.Close();
        await Task.Delay(Released);
        Assert.True(WindowPrivacy.Current.TryShow(first), WindowPrivacy.Current.Failure);
        // WPF draws only after this method returns to the dispatcher.
        var hdc = Native.GetDC(Handle(first));
        try { Assert.Equal($"{45 << 16 | 37 << 8 | 32:X6}", $"{GetPixel(hdc, 1, 1):X6}"); }
        finally { Native.ReleaseDC(Handle(first), hdc); }
    });

    [DllImport("gdi32.dll")]
    private static extern uint GetPixel(IntPtr hdc, int x, int y);

    private static Task Check(Func<CaptWindow, CaptWindow, List<(CaptWindow, bool)>, Task> check) => UiThread.Run(async () =>
    {
        WindowRenderTests.EnsureAppResources();
        var privacy = WindowPrivacy.Current;
        var (quitting, enabled) = (CaptWindow.IsQuitting, privacy.Enabled);
        CaptWindow.IsQuitting = false;
        privacy.SetProtection(false);
        var windows = new[] { OffScreen(), OffScreen() };
        var shown = new List<(CaptWindow, bool)>();
        foreach (var window in windows)
        {
            new WindowInteropHelper(window).EnsureHandle();
            Listen(window, (message, wParam) =>
            {
                if (message == WmShowWindow) shown.Add((window, wParam != 0));
            });
        }
        try
        {
            using (new WindowGraphics(Delay)) await check(windows[0], windows[1], shown);
            // Other tests draw as usual.
            Assert.Equal(RenderMode.Default, RenderOptions.ProcessRenderMode);
        }
        finally
        {
            CaptWindow.IsQuitting = true;
            foreach (var window in windows) window.Close();
            CaptWindow.IsQuitting = quitting;
            privacy.SetProtection(enabled);
            privacy.Resume();
        }
    });

    private static CaptWindow OffScreen() => new()
    {
        WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Width = 300, Height = 200,
        ShowActivated = false, ShowInTaskbar = false
    };

    private static IntPtr Handle(Window window) => new WindowInteropHelper(window).Handle;

    private static void Listen(Window window, Action<int, nint> received) =>
        HwndSource.FromHwnd(Handle(window)).AddHook((IntPtr _, int message, IntPtr wParam, IntPtr _, ref bool _) =>
        {
            received(message, wParam);
            return 0;
        });
}
