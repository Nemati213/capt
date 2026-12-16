using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.Capture;

/// <summary>A borderless window that covers one display while the user drags a rectangle.</summary>
internal sealed class SelectionWindow : Window
{
    private const string Hint = "Выделите область мышью  ·  Esc — отмена";
    private static readonly Brush Shade = Frozen(new SolidColorBrush(Color.FromArgb(115, 0, 0, 0)));
    private static readonly Brush HintBackground = Frozen(new SolidColorBrush(Color.FromArgb(204, 0, 0, 0)));
    private static readonly Pen Border = Frozen(new Pen(Brushes.White, 1));
    // A fully transparent pixel would let the click reach the window underneath.
    private static readonly Brush HitTestable = Frozen(new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)));

    private readonly bool _stealth;
    private readonly Action<bool> _onDraggingChanged;
    private readonly Action<CaptureRegion?> _onFinish;
    private (int X, int Y)? _start;
    private PixelRect _selection;
    private bool _isDragging;

    public SelectionWindow(MonitorDescriptor monitor, bool stealth, Action<bool> onDraggingChanged,
                           Action<CaptureRegion?> onFinish)
    {
        Monitor = monitor;
        _stealth = stealth;
        _onDraggingChanged = onDraggingChanged;
        _onFinish = onFinish;

        Title = "Выделение области";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = HitTestable;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = !stealth;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000;
        Top = -32000;
        Width = 1;
        Height = 1;
        if (!stealth) Cursor = Cursors.Cross;
        AutomationProperties.SetName(this, "Выделите область мышью. Escape — отмена.");

        SourceInitialized += (_, _) => PlaceOnMonitor(applyStyle: true);
        DpiChanged += (_, _) => PlaceOnMonitor(applyStyle: false);
    }

    public MonitorDescriptor Monitor { get; }

    public IntPtr Handle => new WindowInteropHelper(this).Handle;

    private void PlaceOnMonitor(bool applyStyle)
    {
        var handle = Handle;
        if (applyStyle)
        {
            var style = Native.GetWindowLongPtr(handle, Native.GwlExStyle).ToInt64() | Native.WsExToolWindow;
            if (_stealth) style |= Native.WsExNoActivate;
            Native.SetWindowLongPtr(handle, Native.GwlExStyle, new IntPtr(style));
            DisplayAffinity.ApplyToWindow(this, DisplayAffinity.IsGlobalProtectionEnabled);
        }
        var bounds = Monitor.Bounds;
        var flags = Native.SwpShowWindow | (_stealth ? Native.SwpNoActivate : 0);
        Native.SetWindowPos(handle, Native.HwndTopmost, bounds.X, bounds.Y, bounds.Width, bounds.Height, flags);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        _start = Monitors.MessagePosition();
        _selection = default;
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_start is null || e.LeftButton != MouseButtonState.Pressed) return;
        if (_stealth && !_isDragging)
        {
            _isDragging = true;
            _onDraggingChanged(true);
        }
        UpdateSelection();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_start is null) return;
        UpdateSelection();
        _start = null;
        ReleaseMouseCapture();
        e.Handled = true;

        if (CaptureGeometry.IsUsableSelection(_selection))
        {
            _onFinish(new CaptureRegion(Monitor.Id, _selection));
            return;
        }
        if (_isDragging)
        {
            _isDragging = false;
            _onDraggingChanged(false);
        }
        _selection = default;
        InvalidateVisual();
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        _onFinish(null);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        _onFinish(null);
    }

    private void UpdateSelection()
    {
        if (_start is not { } start) return;
        var end = Monitors.MessagePosition();
        _selection = CaptureGeometry.SelectionBetween(start.X, start.Y, end.X, end.Y, Monitor.Bounds);
        if (!_stealth) InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        if (_stealth) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        Geometry shade = new RectangleGeometry(bounds);
        if (!_selection.IsEmpty)
        {
            var selection = new Rect((_selection.X - Monitor.Bounds.X) / dpi.DpiScaleX,
                                     (_selection.Y - Monitor.Bounds.Y) / dpi.DpiScaleY,
                                     _selection.Width / dpi.DpiScaleX,
                                     _selection.Height / dpi.DpiScaleY);
            shade = new CombinedGeometry(GeometryCombineMode.Exclude, shade, new RectangleGeometry(selection));
            context.DrawGeometry(Shade, null, shade);
            selection.Inflate(-0.5, -0.5);
            context.DrawRectangle(null, Border, selection);
            return;
        }

        context.DrawGeometry(Shade, null, shade);
        DrawHint(context, bounds, dpi);
    }

    private static void DrawHint(DrawingContext context, Rect bounds, DpiScale dpi)
    {
        var text = new FormattedText(Hint, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                                     new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Medium,
                                                  FontStretches.Normal),
                                     14, Brushes.White, dpi.PixelsPerDip);
        var pill = new Rect(bounds.Width / 2 - text.Width / 2 - 14, 45, text.Width + 28, text.Height + 14);
        context.DrawRoundedRectangle(HintBackground, null, pill, pill.Height / 2, pill.Height / 2);
        context.DrawText(text, new Point(pill.X + 14, pill.Y + 7));
    }

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
