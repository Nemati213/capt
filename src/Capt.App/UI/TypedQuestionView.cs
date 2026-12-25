using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.UI;

internal interface ITypedQuestionView : IDisposable
{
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
/// The typed question above the pointer in both modes, with the size and colour of the profile's text at the pointer.
/// It has a backdrop, unlike an answer: the user must see on any page that the keyboard belongs to Capt.
/// Answers appear below the pointer, so both stay readable.
/// </summary>
/// <param name="answer">Where the answer line is now, if it is on screen.</param>
/// <param name="memory">How much of the dialog goes along with the question.</param>
internal sealed class TypedQuestionView(ISettingsStore settings, Func<PixelRect?> answer, Func<string?>? memory = null) : ITypedQuestionView
{
    internal const string Unprotected = "Ввод не включён: набранный текст нельзя показать с защитой от захвата.";
    internal const string FullScreen = "Ввод не включён: в профиле выбрано скрывать строки поверх полноэкранных окон.";
    private const string Caret = "▏";
    private const int Gap = 10;

    private readonly CursorTracker _tracker = new();
    private AnswerLineWindow? _window;
    private PixelRect _frame;
    private double _scale = 1;
    private int _lines;
    private double _width;

    internal AnswerLineWindow? Window => _window;

    // Stealth Mode shows text only with a confirmed protection, like every other output there.
    private bool Allowed => WindowPrivacy.Current is { Hidden: false, Failure: null } privacy &&
        (privacy.Enabled || !settings.Current.StealthMode);

    private TextOutputSettings Output
    {
        get
        {
            var profile = settings.Current.AnswerOutput;
            return new()
            {
                Destination = TextDestination.CursorCard, FontSize = profile.FontSize, CursorFontSize = profile.CursorFontSize,
                Tint = profile.Tint, CursorTint = profile.CursorTint, TextOpacity = profile.TextOpacity,
                CursorOpacity = profile.CursorOpacity, CursorWidth = profile.CursorWidth, CursorLines = profile.CursorLines,
                CursorOffsetX = profile.CursorOffsetX, CursorOffsetY = profile.CursorOffsetY, CursorShadow = profile.CursorShadow
            };
        }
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
        var output = Output;
        var width = output.CursorWidth - 2 * AnswerLineWindow.HorizontalPadding - 3;
        var lines = Layout(text, notice, Hint, output.CursorLines, line => AnswerLines.Wrap(line, width,
            part => AnswerLineWindow.Measure(part, _scale, output.Size(13))));
        _lines = output.CursorLines = lines.Count;
        // The backdrop is no wider than its text.
        _width = Math.Min(output.CursorWidth, lines.Max(line => AnswerLineWindow.Measure(line, _scale, output.Size(13))) +
            2 * AnswerLineWindow.HorizontalPadding + 3);
        _frame = Frame(monitor, point, output);
        _window ??= new AnswerLineWindow();
        _window.Present(_frame, AnswerPalette.LightOnDark, string.Join("\n", lines), output.Alpha(), output, plate: true);
        return _window.IsVisible ? null : Unprotected;
    }

    /// <summary>The end of the question, because that is where the user types. A notice always stays visible.</summary>
    internal static List<string> Layout(string? text, string? notice, string hint, int limit, Func<string, List<string>> wrap)
    {
        IEnumerable<string> Lines(string part) => part.Split('\n').SelectMany(line =>
            wrap(line) is { Count: > 0 } lines ? lines : [""]);
        var body = text is null ? [] : text.Length == 0 ? Lines(hint) : Lines(text + Caret).TakeLast(limit);
        return [.. notice is null ? [] : Lines(notice), .. body];
    }

    private PixelRect Frame(MonitorDescriptor monitor, (int X, int Y) point, TextOutputSettings output) =>
        CursorPlacement.FitAbove(monitor.WorkArea, point, _tracker.Scale, _width,
            1.36 * _lines * output.Size(13) + 8, output.CursorOffsetX, Gap, output.CursorOffsetY, answer());

    public bool Follow()
    {
        if (_window is not { IsVisible: true } || !Allowed) return false;
        var point = Monitors.CursorPosition();
        if (_tracker.Locate(point) is not { } monitor) return false;
        var frame = Frame(monitor, point, Output);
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
    }

    public void Dispose()
    {
        Hide();
        _window?.Close();
        _window = null;
    }
}
