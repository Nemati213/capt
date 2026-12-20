using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Capt.App.Audio;
using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.UI;

/// <summary>
/// The Capt button of Stealth Mode on the taskbar, just before the notification area: the counterpart of the
/// macOS status item. It shows the Capt icon, the status code or the scrolling answer, never takes focus,
/// and opens the Capt menu on a click.
/// </summary>
internal sealed class StatusButtonWindow : Window
{
    private const double StatusTextSize = 13, ScrollingTextSize = 12, IconSize = 16;
    private static readonly Typeface Face = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold,
                                                FontStretches.Normal);
    // A fully transparent pixel would let clicks reach the taskbar underneath.
    private static readonly Brush HitTestable = Frozen(new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)));
    private static readonly Lazy<BitmapSource> CaptIcon = new(() =>
    {
        var decoder = BitmapDecoder.Create(new Uri("pack://application:,,,/Capt;component/Assets/Capt.ico"),
                                           BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        return decoder.Frames.OrderByDescending(frame => frame.PixelWidth).First();
    });

    private readonly StatusButton _button;
    private readonly CaptureSession _session;
    private readonly RecordingSession? _recording;
    private readonly DispatcherTimer _frames = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
    // Keeps the button above the taskbar, which comes to the front when clicked, and follows its changes.
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch _clock = new();
    private string? _scrolling;
    private double _scrollingWidth;
    private bool _lightTaskbar;
    private double _offset;
    private TimeSpan _lastFrame;
    private PixelRect _frame;

    public StatusButtonWindow(StatusButton button, CaptureSession session, Action showMenu, RecordingSession? recording = null)
    {
        _button = button;
        _session = session;
        _recording = recording;
        Title = "Capt";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = HitTestable;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000;
        Top = -32000;
        Width = 1;
        Height = 1;
        ToolTip = "Capt";
        SourceInitialized += (_, _) =>
        {
            var style = Native.GetWindowLongPtr(Handle, Native.GwlExStyle).ToInt64() |
                        Native.WsExNoActivate | Native.WsExToolWindow;
            Native.SetWindowLongPtr(Handle, Native.GwlExStyle, new IntPtr(style));
            OwnWindows.ShownDuringSelection.Add(Handle);
        };
        Closed += (_, _) => OwnWindows.ShownDuringSelection.Remove(Handle);
        MouseUp += (_, e) =>
        {
            if (e.ChangedButton is MouseButton.Left or MouseButton.Right) showMenu();
        };

        _frames.Tick += (_, _) => Advance();
        _watch.Tick += (_, _) => Refresh();
        _button.Changed += Refresh;
        if (_recording is not null) _recording.Changed += InvalidateVisual;
        _session.PropertyChanged += OnSessionChanged;
        SystemParameters.StaticPropertyChanged += OnDesktopChanged;
        Refresh();
    }

    private IntPtr Handle => new WindowInteropHelper(this).Handle;

    /// <summary>Where the button is, in pixels, while it is shown. Used by tests.</summary>
    internal PixelRect? ShownFrame => IsVisible ? _frame : null;

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CaptureSession.IsStealthEnabled)) Refresh();
    }

    private void OnDesktopChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(SystemParameters.WorkArea))
            Dispatcher.InvokeAsync(Refresh);
    }

    /// <summary>Shows, places or hides the button and starts or stops the scrolling answer.</summary>
    public void Refresh()
    {
        if (WindowPrivacy.Current.Hidden || !_session.IsStealthEnabled || Taskbar.Primary() is not { } taskbar ||
            Monitors.ForWindow(taskbar.Handle) is not { } monitor ||
            // Like the macOS menu bar, the button gives way to full-screen apps.
            Desktop.HasFullScreenWindow(monitor.Bounds))
        {
            StopScrolling();
            _watch.IsEnabled = _session.IsStealthEnabled && !WindowPrivacy.Current.Hidden;
            if (IsVisible) Hide();
            return;
        }

        _lightTaskbar = StatusIconRenderer.IsTaskbarLight();
        _frame = StatusButtonPlacement.Frame(taskbar.Bounds, taskbar.NotifyArea, Desktop.Scale(monitor), _button.Width);
        if (!IsVisible && !WindowPrivacy.Current.TryShow(this)) return;
        for (var pass = 0; pass < 2; pass++) // The second pass settles the size after a DPI change.
            Native.SetWindowPos(Handle, Native.HwndTopmost, _frame.X, _frame.Y, _frame.Width, _frame.Height,
                                Native.SwpNoActivate);
        _watch.Start();

        if (_button.ScrollingText != _scrolling)
        {
            // More text of a streamed answer continues the pass from where it is.
            var continues = _scrolling is not null && _button.KeepsPosition;
            _scrolling = _button.ScrollingText;
            _scrollingWidth = _scrolling is null ? 0 : Format(_scrolling, _button.Style.Size((int)ScrollingTextSize), true).WidthIncludingTrailingWhitespace;
            if (!continues)
            {
                _offset = 0;
                _clock.Restart();
                // The text rests for a moment before it starts to move.
                _lastFrame = StatusButton.StartPause;
            }
            _frames.IsEnabled = _scrolling is not null;
        }
        var label = _scrolling is not null ? "Capt — бегущая строка"
            : _button.Status is { } status ? $"Capt — {status.Code()}" : "Capt";
        AutomationProperties.SetName(this, _recording?.StatusCode is { } code ? $"{label} · {code}" : label);
        InvalidateVisual();
    }

    private void StopScrolling()
    {
        _frames.Stop();
        _scrolling = null;
        if (_button.ScrollingText is not null) _button.Finish();
    }

    private void Advance()
    {
        if (_scrolling is null) return;
        var now = _clock.Elapsed;
        if (now > _lastFrame)
        {
            // The offset accumulates, so a speed change keeps the position.
            _offset += (now - _lastFrame).TotalSeconds * _button.Speed;
            _lastFrame = now;
        }
        if (_button.IsGrowing)
        {
            // Wait with the newest text at the right edge until more arrives.
            _offset = Math.Min(_offset, Math.Max(0, _scrollingWidth - Math.Max(0, ActualWidth - StatusButton.TextInset)));
            InvalidateVisual();
            return;
        }
        if (_offset >= _scrollingWidth)
        {
            StopScrolling();
            InvalidateVisual();
            return;
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        var height = Math.Min(bounds.Height, Math.Max(StatusButton.TextHeight, _button.Style.Size(12) * 1.5));
        var viewport = new Rect(StatusButton.TextInset / 2, (bounds.Height - height) / 2,
                                Math.Max(0, bounds.Width - StatusButton.TextInset), height);
        var opacity = _button.Opacity;
        context.PushClip(new RectangleGeometry(viewport));
        context.PushOpacity(opacity);
        if (_scrolling is { } line)
        {
            if (_lightTaskbar && _button.Style.Tint != TextTint.Automatic)
                context.DrawRoundedRectangle(Brushes.Black, null, viewport, 3, 3);
            var text = Format(line, _button.Style.Size((int)ScrollingTextSize), true);
            context.DrawText(text, new Point(viewport.X - _offset, viewport.Y + (viewport.Height - text.Height) / 2));
        }
        else if ((_button.Status?.Code() ?? _recording?.StatusCode) is { } code)
        {
            var text = Format(code, StatusTextSize);
            context.DrawText(text, new Point(viewport.X + (viewport.Width - text.Width) / 2,
                                             viewport.Y + (viewport.Height - text.Height) / 2));
        }
        else
        {
            context.DrawImage(CaptIcon.Value, new Rect(bounds.Width / 2 - IconSize / 2, bounds.Height / 2 - IconSize / 2,
                                                   IconSize, IconSize));
        }
        context.Pop();
        context.Pop();
        if (_recording?.StatusCode is not null)
        {
            context.PushOpacity(opacity);
            var color = _recording.Phase == RecordingPhase.Recording ? Brushes.Crimson : Brushes.DarkOrange;
            context.DrawEllipse(color, null, new Point(bounds.Width - 4, bounds.Height / 2), 3, 3);
            context.Pop();
        }
    }

    private FormattedText Format(string text, double size, bool scrolling = false) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, size,
            OutputStyle.BrushFor(scrolling ? _button.Style.Tint : TextTint.Automatic, _lightTaskbar ? Brushes.Black : Brushes.White),
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnClosed(EventArgs e)
    {
        _frames.Stop();
        _watch.Stop();
        _button.Changed -= Refresh;
        if (_recording is not null) _recording.Changed -= InvalidateVisual;
        _session.PropertyChanged -= OnSessionChanged;
        SystemParameters.StaticPropertyChanged -= OnDesktopChanged;
        base.OnClosed(e);
    }

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
