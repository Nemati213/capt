namespace Capt.Core;

/// <summary>Identity of the input, independent of the current selection in the workspace.</summary>
public abstract record AnalysisSource
{
    private AnalysisSource() { }
    public sealed record Screen(Screenshot Image) : AnalysisSource;
    public sealed record Transcript(RecordingEntry? Recording) : AnalysisSource;
    public sealed record Attachments(int ImageCount, IReadOnlyList<RecordingEntry> Recordings) : AnalysisSource;
    /// <summary>A typed question without attachments.</summary>
    public sealed record Question : AnalysisSource;
}

/// <summary>Text includes the marker of an incomplete answer, so every output and the summary show it.</summary>
public sealed record AnalysisResult(AnalysisSource Source, ApiProvider Provider, string Model, string Text)
{
    public AnswerEnd End { get; init; }
    /// <summary>Time from sending to the first part of the answer, when the provider streamed it.</summary>
    public TimeSpan? FirstChunk { get; init; }
    public bool IsPartial => End is AnswerEnd.Interrupted or AnswerEnd.Stopped;

    public static string Marker(AnswerEnd end, string? reason = null) => end switch
    {
        AnswerEnd.Truncated => "[Ответ обрезан по длине. Выберите более длинный ответ в настройках провайдера.]",
        AnswerEnd.Stopped => "[Ответ остановлен. Показана полученная часть.]",
        AnswerEnd.Interrupted => "[Ответ неполный. " + (reason ?? "Связь прервалась.") + "]",
        _ => ""
    };
}

/// <summary>One explicit send and its retries. Never retains credentials.</summary>
internal abstract class AnalysisRequest(AnalysisSource source, ApiProvider provider, string model)
{
    public AnalysisSource Source { get; protected set; } = source;
    public ApiProvider Provider { get; protected set; } = provider;
    public string Model { get; protected set; } = model;

    /// <summary>Length chosen when the request was created. A retry keeps it.</summary>
    public abstract AnswerLength Length { get; }
    public abstract FollowUpInput Input { get; }
    internal long? ContextScope { get; set; }
    /// <summary>The dialog this request belongs to, or null when the profile keeps none.</summary>
    internal DialogScope? Memory { get; set; }
    /// <summary>Earlier turns sent along. Chosen when the request first runs, a retry keeps them.</summary>
    internal IReadOnlyList<DialogTurn>? History { get; set; }
    internal virtual string MemoryQuestion => Input.Question;
    protected AnswerOptions Options(AnswerStream? stream) => new(Length, stream) { History = History ?? [] };

    /// <summary>Only the final answer goes to <paramref name="stream"/>. Intermediate notes are not shown.</summary>
    public abstract Task<string> RunAsync(IAnalysisClient client, string key, string model, Action<string> report,
                                          AnswerStream? stream, CancellationToken cancellation);

    public static string DefaultModel(ApiProvider provider) => provider == ApiProvider.Gemini
        ? ChatCompletionClient.GeminiDefaultModel : ChatCompletionClient.DefaultModel;

    public static string ResolveModel(AppSettings settings, ApiProvider provider)
    {
        var value = provider == ApiProvider.Gemini ? settings.GeminiModel : settings.OpenRouterModel;
        return string.IsNullOrWhiteSpace(value) ? DefaultModel(provider) : value.Trim();
    }
}

internal sealed class ScreenshotAnalysis(Screenshot image, ApiProvider provider, string model,
                                         string question, string? instruction, AnswerLength length = AnswerLength.Normal)
    : AnalysisRequest(new AnalysisSource.Screen(image), provider, model)
{
    public override AnswerLength Length => length;
    public override FollowUpInput Input => new([image], question, instruction, 0);

    public override Task<string> RunAsync(IAnalysisClient client, string key, string model, Action<string> report,
                                           AnswerStream? stream, CancellationToken cancellation) =>
        client.AnalyzeAsync(image.Jpeg, question, instruction, model, key, cancellation, Options(stream));
}
