using System.Diagnostics.CodeAnalysis;

namespace Capt.Core;

public enum TextDestination { Hidden, Window, Overlay, Taskbar, CursorCard } // Taskbar is reserved for old settings.
public enum AnswerVisibility { Manual, Timed, Streaming, UntilHidden }
public enum SignalColor { Yellow, Green, Red, Blue, White, Mint, Pink, Orange }

public sealed class CursorSettings
{
    public bool Enabled { get; set; } = true;
    public int Size { get; set; } = 9;
    public int OffsetX { get; set; } = 16;
    public int OffsetY { get; set; } = 20;
    public int Opacity { get; set; } = 10;
    public SignalColor Waiting { get; set; } = SignalColor.Yellow;
    public SignalColor Ready { get; set; } = SignalColor.Green;
    public SignalColor Error { get; set; } = SignalColor.Red;
    public SignalColor Recording { get; set; } = SignalColor.Blue;
    public SignalColor Brief { get; set; } = SignalColor.White;
    public int ReadySeconds { get; set; } = 2;
    public int ErrorSeconds { get; set; } = 3;
    public int RecordingSeconds { get; set; } = 1;
    public int SnapshotMilliseconds { get; set; } = 500;

    internal void Normalize()
    {
        Size = Math.Clamp(Size, 4, 20);
        OffsetX = Math.Clamp(OffsetX, -60, 60);
        OffsetY = Math.Clamp(OffsetY, -60, 60);
        Opacity = Math.Clamp(Opacity, 1, 10);
        if (!Enum.IsDefined(Waiting)) Waiting = SignalColor.Yellow;
        if (!Enum.IsDefined(Ready)) Ready = SignalColor.Green;
        if (!Enum.IsDefined(Error)) Error = SignalColor.Red;
        if (!Enum.IsDefined(Recording)) Recording = SignalColor.Blue;
        if (!Enum.IsDefined(Brief)) Brief = SignalColor.White;
        ReadySeconds = Math.Clamp(ReadySeconds, 1, 10);
        ErrorSeconds = Math.Clamp(ErrorSeconds, 1, 10);
        RecordingSeconds = Math.Clamp(RecordingSeconds, 1, 10);
        SnapshotMilliseconds = Math.Clamp(SnapshotMilliseconds, 100, 3000) / 100 * 100;
    }
}

public enum TextTint { Automatic, White, Mint, Amber, Sky, Rose, Black }
public enum AfterStopAction { SaveOnly, SaveAndAnalyze }

public sealed class TextOutputSettings
{
    public TextDestination Destination { get; set; }
    public int? StatusItemWidth { get; set; }
    public int? StatusItemScrollSpeed { get; set; }
    public int? StatusItemOpacityStep { get; set; }
    public bool HideFullScreen { get; set; }
    public string? Corner { get; set; }
    public Dictionary<string, int[]> AppPositions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int? TextOpacity { get; set; }
    public TextTint Tint { get; set; }
    public int? FontSize { get; set; }

    // Older profiles only had the shared font, colour and opacity. Inherit them until edited.
    public int? CursorFontSize { get; set; }
    public int? CursorOpacity { get; set; }
    public TextTint? CursorTint { get; set; }
    public int CursorWidth { get; set; } = 316;
    public int CursorLines { get; set; } = 4;
    public int CursorOffsetX { get; set; } = 28;
    public int CursorOffsetY { get; set; } = 36;
    public int CursorPageSeconds { get; set; } = 2;
    public bool CursorShadow { get; set; } = true;

    public int Size(int fallback) => Destination == TextDestination.CursorCard && CursorFontSize is >= 10 and <= 28
        ? CursorFontSize.Value : FontSize is >= 10 and <= 18 ? FontSize.Value : fallback;

    public TextTint Color() => Destination == TextDestination.CursorCard ? CursorTint ?? Tint : Tint;
    public int OpacityStep() => Destination == TextDestination.CursorCard && CursorOpacity is >= 1 and <= 10
        ? CursorOpacity.Value : TextOpacity is >= 1 and <= 10 ? TextOpacity.Value : 10;
    public double Alpha() => OpacityStep() / 10.0;

    public void SetOpacity(int step)
    {
        if (Destination == TextDestination.CursorCard) CursorOpacity = step;
        else TextOpacity = step;
    }

    public AnswerCorner Placement() =>
        Enum.TryParse<AnswerCorner>(Corner, true, out var corner) && Enum.IsDefined(corner)
            ? corner : AnswerCorner.BottomRight;

    internal void Normalize(TextDestination fallback)
    {
        if (Destination == TextDestination.Taskbar)
        {
            Destination = TextDestination.Overlay;
            TextOpacity ??= StatusItemOpacityStep;
        }
        if (!Enum.IsDefined(Destination)) Destination = fallback;
        if (!Enum.IsDefined(Tint)) Tint = TextTint.Automatic;
        if (FontSize is < 10 or > 18) FontSize = null;
        if (CursorFontSize is < 10 or > 28) CursorFontSize = null;
        if (CursorOpacity is < 1 or > 10) CursorOpacity = null;
        if (CursorTint is { } tint && !Enum.IsDefined(tint)) CursorTint = null;
        CursorWidth = Math.Clamp(CursorWidth, 180, 640);
        CursorLines = Math.Clamp(CursorLines, 1, 8);
        CursorOffsetX = Math.Clamp(CursorOffsetX, 0, 120);
        CursorOffsetY = Math.Clamp(CursorOffsetY, 0, 120);
        CursorPageSeconds = Math.Clamp(CursorPageSeconds, 1, 15);
        var positions = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (app, position) in AppPositions ?? [])
            if (position is { Length: 2 }) positions[app] = position;
        AppPositions = positions;
    }
}

/// <summary>
/// Look of the question typed or spoken over other programs. The colour comes from the text at the pointer.
/// </summary>
public sealed class QuestionSettings
{
    public const int MaxOffsetX = 640, MaxOffsetY = 400;
    /// <summary>The user must always see that the keyboard belongs to Capt, so the field is never paler than this.</summary>
    public const int MinOpacity = 5;

    /// <summary>Shows the words themselves. Otherwise only a mark tells that Capt takes the keys.</summary>
    public bool ShowText { get; set; }
    /// <summary>In steps of 10 %. Null follows the answer.</summary>
    public int? Opacity { get; set; }
    public int Width { get; set; } = 316;
    public int Lines { get; set; } = 4;
    public int FontSize { get; set; } = 13;
    /// <summary>Left edge of the text relative to the pointer. Negative moves it to the left.</summary>
    public int OffsetX { get; set; } = 28;
    /// <summary>Negative is the distance from the pointer up to the last line, otherwise down to the first one.</summary>
    public int OffsetY { get; set; } = -10;

    /// <summary>Older profiles showed the question with the layout of the text at the pointer.</summary>
    internal static QuestionSettings From(TextOutputSettings output) => new()
    {
        Width = output.CursorWidth, Lines = output.CursorLines, OffsetX = output.CursorOffsetX,
        FontSize = output.CursorFontSize ?? output.FontSize ?? 13
    };

    internal void Normalize()
    {
        Width = Math.Clamp(Width, 180, 640);
        Lines = Math.Clamp(Lines, 1, 8);
        if (FontSize is < 10 or > 28) FontSize = 13;
        OffsetX = Math.Clamp(OffsetX, -MaxOffsetX, MaxOffsetX);
        OffsetY = Math.Clamp(OffsetY, -MaxOffsetY, MaxOffsetY);
        if (Opacity is < MinOpacity or > 10) Opacity = null;
    }

    public int OpacityStep(TextOutputSettings answer) => Math.Max(MinOpacity, Opacity ?? answer.OpacityStep());
}

public sealed class StealthProfile
{
    public const int DefaultScreenshotLimit = 5;
    public const int MaxScreenshotLimit = 20;
    private int _screenshotLimit = DefaultScreenshotLimit;

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Основной";
    // Process names survive relaunches. PID, start time and audio handles belong to the live session.
    public string? ProcessName { get; set; }
    public string Language { get; set; } = "ru";
    public AfterStopAction AfterStop { get; set; } = AfterStopAction.SaveOnly;
    public bool AutoSendScreenshots { get; set; }
    public bool AutoSendSelection { get; set; }
    /// <summary>How much of a running recording the command for the last minutes sends.</summary>
    public int RecentSeconds { get; set; } = 120;
    public static readonly IReadOnlyList<int> RecentChoices = [30, 120, 300];
    /// <summary>How many earlier questions with their answers go along with a new one. 0 keeps every request on its own.</summary>
    public int MemoryTurns { get; set; }
    public static readonly IReadOnlyList<int> MemoryChoices = [0, 3, 5, 10];
    public int ScreenshotLimit
    {
        get => _screenshotLimit;
        set => _screenshotLimit = value is >= 1 and <= MaxScreenshotLimit ? value : DefaultScreenshotLimit;
    }
    public ApiProvider? TranscriptProvider { get; set; }
    public string? TemplateId { get; set; }
    public AnswerVisibility ShowAnswers { get; set; }
    public int AnswerSeconds { get; set; } = 10;
    public bool CopyAnswers { get; set; }
    public List<SystemPrompt> FollowUps { get; set; } = DefaultFollowUps();

    public static List<SystemPrompt> DefaultFollowUps() =>
    [
        new() { Name = "Короче", Text = "Сократи предыдущий ответ до главной мысли. Сохрани важные детали." },
        new() { Name = "Подробнее", Text = "Разбери предыдущий ответ подробнее. Объясни основные шаги и почему они нужны." },
        new() { Name = "Другой вариант", Text = "Предложи другой вариант предыдущего ответа. Используй другой подход, а не другие слова." },
        new() { Name = "Переведи", Text = "Переведи предыдущий ответ на английский. Если он уже на английском, переведи на русский. Верни только перевод." },
        new() { Name = "Объясни проще", Text = "Объясни предыдущий ответ простыми словами для начинающего." },
        new() { Name = "Продолжи", Text = "Продолжи предыдущий ответ с места остановки. Не повторяй уже сказанное." },
        new() { Name = "Приведи пример", Text = "Покажи на конкретном примере, как применить предыдущий ответ." },
        new() { Name = "Проверь ответ", Text = "Сверь предыдущий ответ с исходным заданием. Укажи и исправь ошибки, отметь, что осталось неясным." }
    ];
    public CursorSettings Cursor { get; set; } = new();
    public TextOutputSettings TranscriptOutput { get; set; } = new();
    public TextOutputSettings AnswerOutput { get; set; } = new() { Destination = TextDestination.Overlay };
    private QuestionSettings? _question;
    /// <summary>A profile saved without it takes the layout of its text at the pointer once.</summary>
    [AllowNull]
    public QuestionSettings Question { get => _question ??= QuestionSettings.From(AnswerOutput); set => _question = value; }

    internal void Normalize()
    {
        if (Language is not ("ru" or "en" or "auto")) Language = "ru";
        if (string.IsNullOrWhiteSpace(ProcessName)) ProcessName = null;
        if (!RecentChoices.Contains(RecentSeconds)) RecentSeconds = 120;
        if (!MemoryChoices.Contains(MemoryTurns)) MemoryTurns = 0;
        if (TranscriptProvider is { } provider && !Enum.IsDefined(provider)) TranscriptProvider = null;
        if (!TranscriptTemplate.All.Any(template => template.Id == TemplateId)) TemplateId = null;
        if (TranscriptProvider is null || TemplateId is null || !Enum.IsDefined(AfterStop))
            AfterStop = AfterStopAction.SaveOnly;
        TranscriptOutput ??= new();
        AnswerOutput ??= new() { Destination = TextDestination.Overlay };
        TranscriptOutput.Normalize(TextDestination.Hidden);
        AnswerOutput.Normalize(TextDestination.Overlay);
        Question.Normalize();
        if (TranscriptOutput.Destination == TextDestination.CursorCard) TranscriptOutput.Destination = TextDestination.Hidden;
        if (!Enum.IsDefined(ShowAnswers)) ShowAnswers = AnswerVisibility.Manual;
        AnswerSeconds = Math.Clamp(AnswerSeconds, 1, 120);
        FollowUps = (FollowUps ?? DefaultFollowUps()).Where(p => p is not null &&
            !string.IsNullOrWhiteSpace(p.Name) && !string.IsNullOrWhiteSpace(p.Text)).DistinctBy(p => p.Id).ToList();
        Cursor ??= new();
        Cursor.Normalize();
        if (AnswerOutput.Destination == TextDestination.Hidden) AnswerOutput.Destination = TextDestination.Overlay;
    }
}
