using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Capt.App.Platform;

namespace Capt.App.UI;

/// <summary>
/// Returns the memory of the graphics card while no <see cref="CaptWindow"/> is open. The card scrolls twice as fast
/// as the processor, but drawing with it takes over 100 MB even for hidden windows. The small texts and marks at the
/// pointer do not need it. Use from the UI thread.
/// </summary>
internal sealed class WindowGraphics : IDisposable
{
    // The card usually starts in 50 ms but sometimes takes a second, and WPF would wait for it before showing a window.
    // So the processor draws the first frame and the card takes over behind a window that is already on the screen.
    private static readonly TimeSpan FirstFrame = TimeSpan.FromMilliseconds(100);
    // Enough for one frame on a busy computer. Nobody waits for it: the windows are already hidden.
    private static readonly TimeSpan HiddenFrame = TimeSpan.FromMilliseconds(500);

    private readonly TimeSpan _delay;
    private readonly DispatcherTimer _timer = new();
    private Action _step = () => { };
    /// <summary>Hidden windows that are drawing one frame without the card.</summary>
    private Window[] _drawing = [];

    /// <param name="delay">How long the card stays ready after the last window closes.</param>
    public WindowGraphics(TimeSpan delay)
    {
        _delay = delay;
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            _step();
        };
        CaptWindow.VisibilityChanged += Update;
        // In Stealth Mode a window may never open, so the card is not started until one does.
        if (!Windows.Any(window => window.IsVisible)) RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
    }

    private static IEnumerable<CaptWindow> Windows => Application.Current.Windows.OfType<CaptWindow>();

    private void Update()
    {
        _timer.Stop();
        StopDrawing();
        if (!Windows.Any(window => window.IsVisible)) Schedule(_delay, Release);
        else if (RenderOptions.ProcessRenderMode != RenderMode.Default) Schedule(FirstFrame, Start);
    }

    private void Schedule(TimeSpan time, Action step)
    {
        _step = step;
        _timer.Interval = time;
        _timer.Start();
    }

    private void Start()
    {
        RenderOptions.ProcessRenderMode = RenderMode.Default;
        // An open window switches to the card when it draws the next frame. Without this the card would start
        // at the first click or key press and delay it.
        foreach (var window in Windows.Where(window => window.IsVisible))
            Native.InvalidateRect(new WindowInteropHelper(window).Handle, 0, false);
    }

    private void Release()
    {
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        // WPF lets go of the card only when it draws the next frame, and it does not draw hidden windows.
        // This message makes it draw one. The windows themselves stay hidden.
        _drawing = [.. Windows];
        foreach (var window in _drawing) SetDrawing(window, true);
        Schedule(HiddenFrame, () =>
        {
            StopDrawing();
            // Closed windows leave about 10 MB of garbage, and an idle Capt would keep it.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        });
    }

    private void StopDrawing()
    {
        foreach (var window in _drawing) SetDrawing(window, false);
        _drawing = [];
    }

    private static void SetDrawing(Window window, bool draw)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle != 0 && !Native.IsWindowVisible(handle)) Native.SendMessage(handle, Native.WmShowWindow, draw ? 1 : 0, 0);
    }

    public void Dispose()
    {
        CaptWindow.VisibilityChanged -= Update;
        _timer.Stop();
        StopDrawing();
        RenderOptions.ProcessRenderMode = RenderMode.Default;
    }
}
