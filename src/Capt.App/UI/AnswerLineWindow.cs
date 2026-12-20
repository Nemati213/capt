using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using Capt.App.Capture;
using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.UI;

/// <summary>
/// The Stealth answer line: one line of text, up to 260×24 units, that never takes focus or the mouse.
/// Counterpart of the NSPanel in StealthAnswerPanel.swift.
/// </summary>
internal sealed class AnswerLineWindow : Window
{
    public const double HorizontalPadding = 6;
    private const double TextSize = 13;
    private double _size = TextSize;
    private TextTint _tint;
    private static readonly Typeface Face = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal,
                                                FontStretches.Normal);

    private string _line = "";
    private AnswerPalette _palette = AnswerPalette.LightOnDark;
    private double _opacity = 1;

    public AnswerLineWindow()
    {
        Title = "Capt";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000;
        Top = -32000;
        Width = 1;
        Height = 1;
        SourceInitialized += (_, _) =>
        {
            var handle = Handle;
            // No focus, no mouse, no Alt+Tab entry.
            var style = Native.GetWindowLongPtr(handle, Native.GwlExStyle).ToInt64() |
                        Native.WsExNoActivate | Native.WsExTransparent | Native.WsExToolWindow;
            Native.SetWindowLongPtr(handle, Native.GwlExStyle, new IntPtr(style));
        };
    }

    private IntPtr Handle => new WindowInteropHelper(this).Handle;

    /// <summary>Width of <paramref name="text"/> in device-independent units.</summary>
    public static double Measure(string text, double pixelsPerDip, double size = TextSize) => Format(text, Brushes.Black, pixelsPerDip, size).Width;

    public void Present(PixelRect frame, AnswerPalette palette, string line, double opacity, TextOutputSettings? output = null)
    {
        _tint = output?.Tint ?? TextTint.Automatic;
        _size = output?.Size(13) ?? TextSize;
        _line = line;
        _palette = _tint == TextTint.Automatic ? palette : AnswerPalette.LightOnDark;
        _opacity = opacity;
        AutomationProperties.SetName(this, line);
        if (!IsVisible && !WindowPrivacy.Current.TryShow(this)) return;
        // The second call settles the size after WPF has applied the new display's DPI.
        for (var pass = 0; pass < 2; pass++)
            Native.SetWindowPos(Handle, Native.HwndTopmost, frame.X, frame.Y, frame.Width, frame.Height,
                                Native.SwpNoActivate);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        if (_line.Length == 0) return;
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        if (_palette.Background() is var (grey, alpha))
            context.DrawRoundedRectangle(Frozen(new SolidColorBrush(Color.FromArgb(alpha, grey, grey, grey))), null,
                                         bounds, 3, 3);
        var level = _palette.Foreground();
        var foreground = OutputStyle.BrushFor(_tint, Frozen(new SolidColorBrush(Color.FromRgb(level, level, level))));
        var text = Format(_line, foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip, _size);
        text.MaxTextWidth = Math.Max(1, bounds.Width - 2 * HorizontalPadding);
        text.MaxLineCount = 1;
        context.PushOpacity(_opacity);
        context.DrawText(text, new Point(HorizontalPadding, (bounds.Height - text.Height) / 2));
        context.Pop();
    }

    private static FormattedText Format(string text, Brush brush, double pixelsPerDip, double size) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, size, brush, pixelsPerDip);

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}

/// <summary>Places, colours and lays out the answer line on the display under the pointer.</summary>
internal sealed class AnswerLineView(ISettingsStore settings, bool live = false) : IAnswerLineView, IDisposable
{
    private TextOutputSettings Output => live ? settings.Current.ActiveProfile.TranscriptOutput : settings.Current.AnswerOutput;
    private AnswerLineWindow? _window;
    private PixelRect _frame;
    private AnswerPalette _palette;
    private double _scale = 1;

    public IReadOnlyList<string>? Prepare(string answer)
    {
        if (Monitors.UnderCursor() is not { } monitor) return null;
        if (settings.Current.AnswerOutput.HideFullScreen && Desktop.HasFullScreenWindow(monitor.Bounds)) return null;
        var scale = Desktop.Scale(monitor);
        var position = live ? AnswerPosition.For(Output.Placement())
                            : AnswerPlacement.PositionFor(settings.Current, Desktop.ForegroundAppId());
        if (AnswerPlacement.Frame(monitor.WorkArea, scale, position) is not { } frame) return null;

        // Read the background once per showing; the colours stay until the line is hidden.
        try
        {
            _palette = live || Output.Tint != TextTint.Automatic
                ? AnswerPalette.LightOnDark
                : AnswerPalettes.FromBgra(GdiScreenCapture.SampleBackground(
                    frame, AnswerPalettes.SampleWidth, AnswerPalettes.SampleHeight));
        }
        catch (CaptureException)
        {
            _palette = AnswerPalette.LightOnDark;
        }
        _frame = frame;
        _scale = scale;
        return Relayout(answer);
    }

    public IReadOnlyList<string> Relayout(string answer)
    {
        var textWidth = _frame.Width / _scale - 2 * AnswerLineWindow.HorizontalPadding;
        return AnswerLines.Wrap(answer, textWidth, text => AnswerLineWindow.Measure(text, _scale, Output.Size(13)));
    }

    public void Show(string line, double opacity)
    {
        _window ??= new AnswerLineWindow();
        _window.Present(_frame, _palette, line, opacity, Output);
    }

    public void Hide() => _window?.Hide();

    internal AnswerLineWindow? Window => _window;

    public void Dispose()
    {
        _window?.Close();
        _window = null;
    }
}
