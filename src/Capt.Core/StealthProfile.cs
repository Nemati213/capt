namespace Capt.Core;

public enum TextDestination { Hidden, Window, Overlay, Taskbar }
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

    internal void Normalize(TextDestination fallback)
    {
        if (!Enum.IsDefined(Destination)) Destination = fallback;
        var positions = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (app, position) in AppPositions ?? [])
            if (position is { Length: 2 }) positions[app] = position;
        AppPositions = positions;
    }
}

public sealed class StealthProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Основной";
    // Process names survive relaunches. PID, start time and audio handles belong to the live session.
    public string? ProcessName { get; set; }
    public string Language { get; set; } = "ru";
    public AfterStopAction AfterStop { get; set; } = AfterStopAction.SaveOnly;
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
