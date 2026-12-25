using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Capt.App.Audio;
using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.UI;

internal static class CursorPlacement
{
    public static PixelRect Fit(PixelRect area, (int X, int Y) cursor, double scale,
                                double width, double height, int dx, int dy)
    {
        int Pixels(double value) => (int)Math.Round(value * scale);
        static int Origin(int p, int offset, int size, int min, int max)
        {
            var start = p + offset;
            if (start + size > max && offset >= 0) start = p - offset - size;
            if (start < min && offset < 0) start = p - offset;
            return Math.Clamp(start, min, max - size);
        }
        var w = Math.Min(Pixels(width), area.Width);
        var h = Math.Min(Pixels(height), area.Height);
        return new(Origin(cursor.X, Pixels(dx), w, area.X, area.Right),
                   Origin(cursor.Y, Pixels(dy), h, area.Y, area.Bottom), w, h);
    }

    // The closest places that leave the pointer itself visible.
    private const int NearAbove = 10, NearBelow = 36;

    /// <summary>
    /// The question at its offset from the pointer: above it when <paramref name="dy"/> is negative, otherwise below.
    /// Near the edge of the display it comes closer to the pointer, then moves to the other side. An answer that is
    /// already on screen stays uncovered.
    /// </summary>
    public static PixelRect FitQuestion(PixelRect area, (int X, int Y) cursor, double scale, double width, double height,
                                        int dx, int dy, PixelRect? answer)
    {
        int Pixels(double value) => (int)Math.Round(value * scale);
        var frame = Fit(area, cursor, scale, width, height, Math.Max(dx, 0), 0);
        // At the edge a shift to the left only stops: the text is above or below the pointer, not beside it.
        if (dx < 0) frame = frame with { X = Math.Clamp(cursor.X + Pixels(dx), area.X, area.Right - frame.Width) };

        var size = frame.Height;
        int Above(int distance) => Math.Max(cursor.Y - Pixels(distance) - size,
            Math.Min(area.Y, cursor.Y - Pixels(Math.Min(distance, NearAbove)) - size));
        int Below(int distance) => Math.Min(cursor.Y + Pixels(distance),
            Math.Max(area.Bottom - size, cursor.Y + Pixels(Math.Min(distance, NearBelow))));
        bool Covers(int top) => answer is { } taken && !CaptureGeometry.Intersect(frame with { Y = top }, taken).IsEmpty;

        var (first, second) = dy < 0 ? (Above(-dy), Below(NearBelow)) : (Below(dy), Above(NearAbove));
        List<int> tops = [first, second];
        if (answer is { } shown)
        {
            var (near, far) = dy < 0 ? (shown.Y - size, shown.Bottom) : (shown.Bottom, shown.Y - size);
            // Next to the answer on the chosen side, but only when the answer is what takes the place.
            tops.Insert(Covers(first) ? 1 : 2, near);
            tops.Add(far);
        }
        foreach (var top in tops)
            if (top >= area.Y && top + size <= area.Bottom && !Covers(top)) return frame with { Y = top };
        return frame with { Y = Math.Clamp(first, area.Y, area.Bottom - size) };
    }

    public static void Move(Window window, PixelRect frame, bool resize = true)
    {
        var handle = new WindowInteropHelper(window).Handle;
        // Moving on the same display only needs one call, without resizing or changing z-order.
        if (!resize)
        {
            Native.SetWindowPos(handle, IntPtr.Zero, frame.X, frame.Y, 0, 0,
                                Native.SwpNoActivate | Native.SwpNoZOrder | Native.SwpNoSize);
            return;
        }
        // Repeat after WPF processes WM_DPICHANGED on a different monitor.
        for (var pass = 0; pass < 2; pass++)
            Native.SetWindowPos(handle, Native.HwndTopmost, frame.X, frame.Y, frame.Width, frame.Height,
                                Native.SwpNoActivate);
    }

    public static void MakePassive(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var style = Native.GetWindowLongPtr(handle, Native.GwlExStyle).ToInt64() |
                    Native.WsExNoActivate | Native.WsExTransparent | Native.WsExToolWindow;
        Native.SetWindowLongPtr(handle, Native.GwlExStyle, new IntPtr(style));
    }
}

/// <summary>Reuse the current display while following the cursor. Refresh for DPI and work area changes.</summary>
internal sealed class CursorTracker
{
    private MonitorDescriptor? _monitor;
    private long _refreshAt;
    internal double Scale { get; private set; }

    internal MonitorDescriptor? Locate((int X, int Y) point, bool force = false)
    {
        var now = Environment.TickCount64;
        if (!force && now < _refreshAt && _monitor?.Bounds is { } area &&
            point.X >= area.X && point.X < area.Right && point.Y >= area.Y && point.Y < area.Bottom)
            return _monitor;

        _monitor = Monitors.At(point);
        if (_monitor is not null) Scale = Desktop.Scale(_monitor);
        _refreshAt = now + 1000;
        return _monitor;
    }
}

internal sealed class CursorIndicator : IDisposable
{
    private readonly CaptureSession _capture;
    private readonly RecordingSession _recording;
    private readonly ISettingsStore _settings;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Ellipse _dot = new() { Stroke = Brushes.Black, StrokeThickness = 0.65 };
    private RecordingPhase _phase;
    private long _until;
    private readonly CursorTracker _tracker = new();
    private PixelRect? _last;
    private bool _pulse;
    internal Window? Window { get; private set; }
    private CursorSettings Style => _settings.Current.ActiveProfile.Cursor;
    private bool Allowed => _capture.IsStealthEnabled && Style.Enabled && _settings.Current.EnableCaptureProtection &&
        WindowPrivacy.Current is { Enabled: true, Hidden: false, Failure: null };

    public CursorIndicator(CaptureSession capture, RecordingSession recording, ISettingsStore settings)
    {
        _capture = capture;
        _recording = recording;
        _settings = settings;
        _phase = recording.Phase;
        capture.PropertyChanged += CaptureChanged;
        recording.Changed += RecordingChanged;
        WindowPrivacy.Current.Changed += CheckPrivacy;
        _timer.Tick += Tick;
    }

    private void CheckPrivacy()
    {
        if (!Allowed) Clear();
    }

    private void CaptureChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CaptureSession.IsStealthEnabled)) Clear();
        if (e.PropertyName == nameof(CaptureSession.StreamingAnswer) && _capture.StreamingAnswer is not null)
            _pulse = true;
        if (e.PropertyName != nameof(CaptureSession.StealthStatus)) return;
        switch (_capture.StealthStatus)
        {
            case StealthStatus.Sending: Show(Style.Waiting, 0); break;
            case StealthStatus.Ready when _capture.Result?.End == AnswerEnd.Interrupted:
            case StealthStatus.Failed: Error(); break;
            case StealthStatus.Ready when _capture.Result?.End == AnswerEnd.Stopped: Clear(); break;
            case StealthStatus.Ready: Show(Style.Ready, Style.ReadySeconds * 1000); break;
            default: Clear(); break;
        }
    }

    private void RecordingChanged()
    {
        var previous = _phase;
        _phase = _recording.Phase;
        if (_phase == previous) return;
        if (_phase == RecordingPhase.Recording) Show(Style.Recording, Style.RecordingSeconds * 1000);
        else if (previous == RecordingPhase.Recording) Show(Style.Brief, Style.RecordingSeconds * 1000);
    }

    public void Snapshot() => Show(Style.Brief, Style.SnapshotMilliseconds);
    public void Error() => Show(Style.Error, Style.ErrorSeconds * 1000);

    private Window CreateWindow()
    {
        var window = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, AllowsTransparency = true,
            Background = Brushes.Transparent, ShowActivated = false, ShowInTaskbar = false, Topmost = true,
            Width = 1, Height = 1, Left = -32000, Top = -32000, Content = _dot
        };
        window.SourceInitialized += (_, _) => CursorPlacement.MakePassive(window);
        return window;
    }

    private void Show(SignalColor color, int milliseconds)
    {
        if (!Allowed) { Clear(); return; }
        _until = milliseconds == 0 ? long.MaxValue : Environment.TickCount64 + milliseconds;
        _pulse = milliseconds == 0 && _capture.StreamingAnswer is not null;
        _dot.Fill = CursorEditor.BrushFor(color);
        Window ??= CreateWindow();
        if (!Window.IsVisible && !WindowPrivacy.Current.TryShow(Window)) return;
        _timer.Start();
        Tick(null, EventArgs.Empty);
    }

    private void Tick(object? sender, EventArgs e)
    {
        if (!Allowed || Window is null) { Clear(); return; }
        if (Environment.TickCount64 >= _until)
        {
            if (_capture.StealthStatus == StealthStatus.Sending) Show(Style.Waiting, 0);
            else Clear();
            return;
        }
        var point = Monitors.CursorPosition();
        if (_tracker.Locate(point, force: _last is null) is not { } monitor) { Clear(); return; }
        var style = Style;
        var frame = CursorPlacement.Fit(monitor.Bounds, point, _tracker.Scale,
                                        style.Size, style.Size, style.OffsetX, style.OffsetY);
        if (_last != frame)
            CursorPlacement.Move(Window, frame, resize: _last?.Width != frame.Width || _last?.Height != frame.Height);
        _last = frame;
        _dot.Opacity = style.Opacity / 10d * (_pulse ? 0.67 + 0.33 * Math.Sin(Environment.TickCount64 / 145d) : 1);
    }

    public void Clear()
    {
        _timer.Stop();
        _last = null;
        Window?.Hide();
    }

    public void Dispose()
    {
        _timer.Stop();
        WindowPrivacy.Current.Changed -= CheckPrivacy;
        _capture.PropertyChanged -= CaptureChanged;
        _recording.Changed -= RecordingChanged;
        Window?.Close();
    }
}
