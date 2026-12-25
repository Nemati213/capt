using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Capt.App.Capture;
using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.UI;

/// <summary>
/// A passive single line or a transparent page of text that follows the pointer.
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
    private bool _card, _outline;
    private int _maxLines;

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
        SourceInitialized += (_, _) => CursorPlacement.MakePassive(this);
    }

    /// <summary>Width of <paramref name="text"/> in device-independent units.</summary>
    public static double Measure(string text, double pixelsPerDip, double size = TextSize) => Format(text, Brushes.Black, pixelsPerDip, size).Width;

    /// <param name="outline">Draws a contrasting edge around the letters, so they are readable on any page.</param>
    public void Present(PixelRect frame, AnswerPalette palette, string line, double opacity, TextOutputSettings? output = null,
                        bool outline = false)
    {
        _outline = outline;
        _card = output?.Destination == TextDestination.CursorCard;
        _tint = output?.Color() ?? TextTint.Automatic;
        _maxLines = _card ? output!.CursorLines : 1;
        Effect = _card && !outline && output!.CursorShadow ? OutputStyle.ShadowFor(_tint) : null;
        _size = output?.Size(13) ?? TextSize;
        _line = line;
        _palette = _tint == TextTint.Automatic ? palette : AnswerPalette.LightOnDark;
        _opacity = opacity;
        AutomationProperties.SetName(this, line);
        if (!IsVisible && !WindowPrivacy.Current.TryShow(this)) return;
        CursorPlacement.Move(this, frame);
        InvalidateVisual();
    }

    /// <summary>Forgets the text, including the name that screen readers get.</summary>
    public void Clear()
    {
        _line = "";
        AutomationProperties.SetName(this, "");
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        if (_line.Length == 0) return;
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        if (!_card && _palette.Background() is var (grey, alpha))
            context.DrawRoundedRectangle(Frozen(new SolidColorBrush(Color.FromArgb(alpha, grey, grey, grey))), null,
                                         bounds, 3, 3);
        var level = _palette.Foreground();
        var foreground = OutputStyle.BrushFor(_tint,
            _card ? Brushes.White : Frozen(new SolidColorBrush(Color.FromRgb(level, level, level))));
        var text = Format(_line, foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip, _size);
        text.MaxTextWidth = Math.Max(1, bounds.Width - 2 * HorizontalPadding);
        text.MaxLineCount = _maxLines;
        var origin = new Point(HorizontalPadding, _card ? 4 : (bounds.Height - text.Height) / 2);
        context.PushOpacity(_opacity);
        if (_outline) context.DrawGeometry(null, OutlineFor(_tint, _size), text.BuildGeometry(origin));
        context.DrawText(text, origin);
        context.Pop();
    }

    /// <summary>Half of the pen lies outside the letters, the rest is covered by them.</summary>
    private static Pen OutlineFor(TextTint tint, double size) => Frozen(new Pen(
        tint == TextTint.Black ? Brushes.White : Brushes.Black, Math.Max(2.5, size / 6)) { LineJoin = PenLineJoin.Round });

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
    private readonly DispatcherTimer _follow = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private bool Card => !live && Output.Destination == TextDestination.CursorCard;
    private readonly CursorTracker _tracker = new();

    private PixelRect CardFrame(MonitorDescriptor monitor, (int X, int Y) point)
    {
        var output = Output;
        return CursorPlacement.Fit(monitor.WorkArea, point, _tracker.Scale, output.CursorWidth,
            1.5 * output.CursorLines * output.Size(13) + 10, output.CursorOffsetX, output.CursorOffsetY);
    }

    private void Follow(object? sender, EventArgs e)
    {
        if (_window is not { IsVisible: true } || WindowPrivacy.Current is not { Enabled: true, Hidden: false })
        { Hide(); return; }
        var point = Monitors.CursorPosition();
        if (_tracker.Locate(point) is not { } monitor) { Hide(); return; }
        var frame = CardFrame(monitor, point);
        if (_frame == frame) return;
        var resize = _scale != _tracker.Scale || frame.Width != _frame.Width || frame.Height != _frame.Height;
        _frame = frame;
        _scale = _tracker.Scale;
        CursorPlacement.Move(_window, frame, resize);
    }

    public IReadOnlyList<string>? Prepare(string answer)
    {
        var point = Monitors.CursorPosition();
        if (_tracker.Locate(point, force: true) is not { } monitor) return null;
        if (settings.Current.AnswerOutput.HideFullScreen && Desktop.HasFullScreenWindow(monitor.Bounds)) return null;
        var scale = _tracker.Scale;
        if (Card)
        {
            _frame = CardFrame(monitor, point);
            _palette = AnswerPalette.LightOnDark;
            _scale = scale;
            return Relayout(answer);
        }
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
        var output = Output;
        var size = output.Size(13);
        var lines = AnswerLines.Wrap(answer, textWidth - (Card ? 3 : 0),
            text => AnswerLineWindow.Measure(text, _scale, size));
        return Card ? lines.Chunk(output.CursorLines).Select(page => string.Join("\n", page)).ToArray() : lines;
    }

    public void Show(string line, double opacity)
    {
        if (WindowPrivacy.Current is not { Enabled: true, Hidden: false }) return;
        _window ??= new AnswerLineWindow();
        _window.Present(_frame, _palette, line, opacity, Output);
        if (Card && !_follow.IsEnabled && _window.IsVisible)
        {
            _follow.Tick += Follow;
            _follow.Start();
        }
    }

    public void Hide()
    {
        _follow.Stop();
        _follow.Tick -= Follow;
        _window?.Hide();
    }

    internal AnswerLineWindow? Window => _window;

    /// <summary>Where the text is now, or null while nothing is shown.</summary>
    internal PixelRect? Shown => _window is { IsVisible: true } ? _frame : null;

    public void Dispose()
    {
        Hide();
        _window?.Close();
        _window = null;
    }
}
