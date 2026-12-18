namespace Capt.Core;

public enum TextDestination { Hidden, Window, Overlay, Taskbar }
public enum TextTint { Automatic, White, Mint, Amber, Sky, Rose }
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

    public int Size(int fallback) => FontSize is >= 10 and <= 18 ? FontSize.Value : fallback;
    public double Alpha(bool taskbar = false) =>
        ((taskbar ? StatusItemOpacityStep : TextOpacity) is >= 1 and <= 10 and int value ? value : 10) / 10.0;

    public AnswerCorner Placement() =>
        Enum.TryParse<AnswerCorner>(Corner, true, out var corner) && Enum.IsDefined(corner)
            ? corner : AnswerCorner.BottomRight;

    internal void Normalize(TextDestination fallback)
    {
        if (!Enum.IsDefined(Destination)) Destination = fallback;
        if (!Enum.IsDefined(Tint)) Tint = TextTint.Automatic;
        if (FontSize is < 10 or > 18) FontSize = null;
        var positions = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (app, position) in AppPositions ?? [])
            if (position is { Length: 2 }) positions[app] = position;
        AppPositions = positions;
    }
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
    public int ScreenshotLimit
    {
        get => _screenshotLimit;
        set => _screenshotLimit = value is >= 1 and <= MaxScreenshotLimit ? value : DefaultScreenshotLimit;
    }
    public ApiProvider? TranscriptProvider { get; set; }
    public string? TemplateId { get; set; }
    public TextOutputSettings TranscriptOutput { get; set; } = new();
    public TextOutputSettings AnswerOutput { get; set; } = new() { Destination = TextDestination.Taskbar };

    internal void Normalize()
    {
        if (Language is not ("ru" or "en" or "auto")) Language = "ru";
        if (string.IsNullOrWhiteSpace(ProcessName)) ProcessName = null;
        if (TranscriptProvider is { } provider && !Enum.IsDefined(provider)) TranscriptProvider = null;
        if (!TranscriptTemplate.All.Any(template => template.Id == TemplateId)) TemplateId = null;
        if (TranscriptProvider is null || TemplateId is null || !Enum.IsDefined(AfterStop))
            AfterStop = AfterStopAction.SaveOnly;
        TranscriptOutput ??= new();
        AnswerOutput ??= new() { Destination = TextDestination.Taskbar };
        TranscriptOutput.Normalize(TextDestination.Hidden);
        AnswerOutput.Normalize(TextDestination.Taskbar);
        if (AnswerOutput.Destination == TextDestination.Hidden) AnswerOutput.Destination = TextDestination.Taskbar;
    }
}
