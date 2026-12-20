using Capt.Core;

namespace Capt.Core.Tests;

internal sealed class FakeKeyStore(string key = "") : IApiKeyStore
{
    public string Key { get; private set; } = key;
    public Exception? LoadError { get; set; }
    public int Loads { get; private set; }

    public string Load()
    {
        Loads++;
        if (LoadError is not null) throw LoadError;
        return Key;
    }

    public void Save(string key) => Key = key;
}

internal sealed class FakeClient : IAnalysisClient
{
    public Func<string>? Respond { get; set; } = () => "ответ";
    public Func<CancellationToken, Task<string>>? RespondImage { get; set; }
    public Func<CancellationToken, Task<string>>? RespondText { get; set; }
    public List<(string Prompt, string? System, string Model, string Key)> Calls { get; } = [];
    public List<(string Text, string? System, string Model, string Key)> TranscriptCalls { get; } = [];
    public List<AnswerOptions?> Options { get; } = [];
    /// <summary>Plays a provider that streams parts of its answer into the given stream.</summary>
    public Func<AnswerStream?, CancellationToken, Task<string>>? Stream { get; set; }

    public Task<string> AnalyzeTextAsync(string text, string? systemPrompt, string model, string apiKey,
                                        CancellationToken cancellationToken = default, AnswerOptions? options = null)
    {
        TranscriptCalls.Add((text, systemPrompt, model, apiKey));
        Options.Add(options);
        if (Stream is not null) return Stream(options?.Stream, cancellationToken);
        return RespondText?.Invoke(cancellationToken) ?? Task.FromResult(Respond!());
    }

    public List<(Screenshot[] Images, string Prompt)> Batches { get; } = [];

    public Task<string> AnalyzeImagesAsync(IReadOnlyList<Screenshot> images, string prompt, string? systemPrompt,
                                           string model, string apiKey, CancellationToken cancellationToken, AnswerOptions? options = null)
    {
        Batches.Add((images.ToArray(), prompt));
        Calls.Add((prompt, systemPrompt, model, apiKey));
        Options.Add(options);
        if (Stream is not null) return Stream(options?.Stream, cancellationToken);
        return RespondImage?.Invoke(cancellationToken) ?? Task.FromResult(Respond!());
    }

    public Task<string> AnalyzeAsync(byte[] jpeg, string prompt, string? systemPrompt, string model, string apiKey,
                                     CancellationToken cancellationToken = default, AnswerOptions? options = null)
    {
        Calls.Add((prompt, systemPrompt, model, apiKey));
        Options.Add(options);
        if (Stream is not null) return Stream(options?.Stream, cancellationToken);
        return RespondImage?.Invoke(cancellationToken) ?? Task.FromResult(Respond!());
    }
}

internal sealed class FakeCapture : IScreenCapture
{
    public Exception? Error { get; set; }
    public List<CaptureRegion?> Regions { get; } = [];

    public Task<Screenshot> TakeScreenshotAsync(CaptureRegion? region)
    {
        Regions.Add(region);
        if (Error is not null) throw Error;
        return Task.FromResult(new Screenshot([1, 2, 3], 10, 10));
    }
}

internal sealed class FakePicker : IRegionPicker
{
    public CaptureRegion? Result { get; set; } = new("\\\\.\\DISPLAY1", new PixelRect(0, 0, 10, 10));
    public List<bool> StealthCalls { get; } = [];

    public Task<CaptureRegion?> SelectAsync(bool stealth, Action<bool> onDraggingChanged)
    {
        StealthCalls.Add(stealth);
        onDraggingChanged(true);
        return Task.FromResult(Result);
    }
}

internal sealed class Harness
{
    public MemorySettingsStore Settings { get; } = new();
    public FakeKeyStore Keys { get; init; } = new("sk-test");
    public FakeClient Client { get; } = new();
    public FakeKeyStore GeminiKeys { get; } = new();
    public FakeClient GeminiClient { get; } = new();
    public FakeCapture Capture { get; } = new();
    public FakePicker Picker { get; } = new();

    public CaptureSession Create(TimeSpan? failedDuration = null) =>
        new(Settings, new(Keys, Client), new(GeminiKeys, GeminiClient), Capture, Picker, failedDuration);
}
