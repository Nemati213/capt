namespace Capt.Core;

/// <summary>Identity of the input, independent of the current selection in the workspace.</summary>
public abstract record AnalysisSource
{
    private AnalysisSource() { }
    public sealed record Screen(Screenshot Image) : AnalysisSource;
    public sealed record Transcript(RecordingEntry? Recording) : AnalysisSource;
    public sealed record Attachments(int ImageCount, IReadOnlyList<RecordingEntry> Recordings) : AnalysisSource;
}

public sealed record AnalysisResult(AnalysisSource Source, ApiProvider Provider, string Model, string Text);

/// <summary>One explicit send and its retries. Never retains credentials.</summary>
internal abstract class AnalysisRequest(AnalysisSource source, ApiProvider provider, string model)
{
    public AnalysisSource Source { get; protected set; } = source;
    public ApiProvider Provider { get; protected set; } = provider;
    public string Model { get; protected set; } = model;

    public abstract Task<string> RunAsync(IAnalysisClient client, string key, Action<string> report,
                                          CancellationToken cancellation);

    public static string DefaultModel(ApiProvider provider) => provider == ApiProvider.Gemini
        ? ChatCompletionClient.GeminiDefaultModel : ChatCompletionClient.DefaultModel;

    public static string ResolveModel(AppSettings settings, ApiProvider provider)
    {
        var value = provider == ApiProvider.Gemini ? settings.GeminiModel : settings.OpenRouterModel;
        return string.IsNullOrWhiteSpace(value) ? DefaultModel(provider) : value.Trim();
    }
}

internal sealed class ScreenshotAnalysis(Screenshot image, ApiProvider provider, string model,
                                         string question, string? instruction)
    : AnalysisRequest(new AnalysisSource.Screen(image), provider, model)
{
    public override Task<string> RunAsync(IAnalysisClient client, string key, Action<string> report,
                                           CancellationToken cancellation) =>
        client.AnalyzeAsync(image.Jpeg, question, instruction, Model, key, cancellation);
}
