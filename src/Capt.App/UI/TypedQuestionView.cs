using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.UI;

internal interface ITypedQuestionView : IDisposable
{
    /// <summary>False when the profile hides the words of the question and leaves only the mark.</summary>
    bool ShowsText { get; }
    /// <summary>
    /// Shows the text, a hint while it is empty, or only the notice when it is null. Returns the reason when it
    /// cannot be on screen.
    /// </summary>
    string? Show(string? text, string? notice);
    /// <summary>Moves the text after the pointer. Returns false once it is no longer on screen.</summary>
    bool Follow();
    void Hide();
}

/// <summary>
/// The typed question next to the pointer in both modes, or only a mark in its place. The profile keeps its look apart
/// from the answer, the colour is the one of the text at the pointer. The letters have an outline instead of a backdrop:
/// the user must see on any page that the keyboard belongs to Capt.
/// </summary>
/// <param name="answer">Where the answer line is now, if it is on screen.</param>
/// <param name="memory">How much of the dialog goes along with the question.</param>
internal sealed class TypedQuestionView(ISettingsStore settings, Func<PixelRect?> answer, Func<string?>? memory = null) : ITypedQuestionView
{
    internal const string Unprotected = "Ввод не включён: набранный текст нельзя показать с защитой от захвата.";
    internal const string FullScreen = "Ввод не включён: в профиле выбрано скрывать строки поверх полноэкранных окон.";
    private const string Caret = "▏";
    internal const string Mark = "●";

    private readonly CursorTracker _tracker = new();
    private AnswerLineWindow? _window;
    private PixelRect _frame;
    private double _scale = 1;
    private int _lines;
    private double _width;
    private (string? Text, string? Notice, (int, int, int, bool, int) Look) _shown;

    internal AnswerLineWindow? Window => _window;

    // Stealth Mode shows text only with a confirmed protection, like every other output there.
    private bool Allowed => WindowPrivacy.Current is { Hidden: false, Failure: null } privacy &&
        (privacy.Enabled || !settings.Current.StealthMode);

    private QuestionSettings Layout => settings.Current.ActiveProfile.Question;
    private int Opacity => Layout.OpacityStep(settings.Current.AnswerOutput);
    private (int, int, int, bool, int) Look => (Layout.Width, Layout.Lines, Layout.FontSize, Layout.ShowText, Opacity);
    public bool ShowsText => Layout.ShowText;

    private TextOutputSettings Style(int lines)
    {
        var answer = settings.Current.AnswerOutput;
        return new()
        {
            Destination = TextDestination.CursorCard, CursorFontSize = Layout.FontSize, CursorLines = lines,
            Tint = answer.Tint, CursorTint = answer.CursorTint, CursorOpacity = Opacity
        };
    }

    private string Hint => "Вопрос для ИИ" + Caret + "\n" +
        (settings.Current.Shortcuts.Label(CaptAction.TypeQuestion) is { } key ? $"{key} — отправить · " : "") + "Esc — отменить" +
        (memory?.Invoke() is { } label ? "\n" + label : "");

    public string? Show(string? text, string? notice)
    {
        if (!Allowed) return Unprotected;
        var point = Monitors.CursorPosition();
        if (_tracker.Locate(point, force: _window is not { IsVisible: true }) is not { } monitor) return Unprotected;
        if (_window is not { IsVisible: true } && settings.Current.AnswerOutput.HideFullScreen &&
            Desktop.HasFullScreenWindow(monitor.Bounds)) return FullScreen;
        _scale = _tracker.Scale;
        var layout = Layout;
        double Measure(string line) => AnswerLineWindow.Measure(line, _scale, layout.FontSize);
        const double Padding = 2 * AnswerLineWindow.HorizontalPadding + 3;
        // The hidden words must not get into the window at all: screen readers read its name.
        var lines = Arrange(text is null || layout.ShowText ? text : "", notice, layout.ShowText ? Hint : Mark, layout.Lines,
                            line => AnswerLines.Wrap(line, layout.Width - Padding, Measure));
        _lines = lines.Count;
        // No wider than the text, so that a short question stays next to the pointer at the edge of the display.
        _width = Math.Min(layout.Width, lines.Max(Measure) + Padding);
        _shown = (text, notice, Look);
        _frame = Frame(monitor, point);
        _window ??= new AnswerLineWindow();
        var style = Style(_lines);
        _window.Present(_frame, AnswerPalette.LightOnDark, string.Join("\n", lines), style.Alpha(), style,
                        outline: true);
        return _window.IsVisible ? null : Unprotected;
    }

    /// <summary>The end of the question, because that is where the user types. A notice always stays visible.</summary>
    internal static List<string> Arrange(string? text, string? notice, string hint, int limit, Func<string, List<string>> wrap)
    {
        IEnumerable<string> Lines(string part) => part.Split('\n').SelectMany(line =>
            wrap(line) is { Count: > 0 } lines ? lines : [""]);
        var body = text is null ? [] : text.Length == 0 ? Lines(hint) : Lines(text + Caret).TakeLast(limit);
        return [.. notice is null ? [] : Lines(notice), .. body];
    }

    private PixelRect Frame(MonitorDescriptor monitor, (int X, int Y) point) =>
        CursorPlacement.FitQuestion(monitor.WorkArea, point, _tracker.Scale, _width,
            1.36 * _lines * Layout.FontSize + 8, Layout.OffsetX, Layout.OffsetY, answer());

    public bool Follow()
    {
        if (_window is not { IsVisible: true } || !Allowed) return false;
        // The look was changed in the settings while the text is on screen.
        if (_shown.Look != Look) return Show(_shown.Text, _shown.Notice) is null;
        var point = Monitors.CursorPosition();
        if (_tracker.Locate(point) is not { } monitor) return false;
        var frame = Frame(monitor, point);
        if (frame == _frame) return true;
        var resize = _scale != _tracker.Scale || frame.Width != _frame.Width || frame.Height != _frame.Height;
        _frame = frame;
        _scale = _tracker.Scale;
        CursorPlacement.Move(_window, frame, resize);
        return true;
    }

    public void Hide()
    {
        if (_window is null) return;
        _window.Hide();
        // The typed text must not stay in a hidden window.
        _window.Clear();
        _shown = default;
    }

    public void Dispose()
    {
        Hide();
        _window?.Close();
        _window = null;
    }
}
