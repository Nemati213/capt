using Capt.Core;

namespace Capt.Core.Tests;

public class AnalysisRequestTests
{
    [Theory]
    [InlineData(true, ApiProvider.OpenRouter)]
    [InlineData(false, ApiProvider.OpenRouter)]
    [InlineData(true, ApiProvider.Gemini)]
    [InlineData(false, ApiProvider.Gemini)]
    public async Task CancelIgnoresLateAnswerAndRetryUsesOriginalScreenshotAndSettings(bool stealth, ApiProvider provider)
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = stealth;
        rig.Settings.Current.ActiveProfile.AutoSendScreenshots = stealth;
        rig.Settings.Current.Provider = provider;
        rig.GeminiKeys.Save("gemini-key");
        var client = provider == ApiProvider.Gemini ? rig.GeminiClient : rig.Client;
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        session.Prompt = "вопрос";
        session.SaveSystemPrompt(new SystemPrompt { Name = "один", Text = "инструкция" });
        session.Model = " initial ";
        var pending = new TaskCompletionSource<string>();
        CancellationToken token = default;
        client.RespondImage = ct => { token = ct; return pending.Task; };
        if (!stealth) await session.CaptureAsync(false);
        Task running = stealth ? session.CaptureAsync(false) : session.SendAsync();
        var image = session.Screenshot;
        Assert.True(session.CanCancelAnalysis);
        Assert.False(session.CanRetryAnalysis);
        session.CancelAnalysis();
        Assert.True(token.IsCancellationRequested);
        Assert.False(session.CanCancelAnalysis);
        pending.SetResult("поздний ответ");
        await running;
        Assert.Null(session.Result);
        Assert.Null(session.ErrorMessage);
        Assert.Null(session.StealthStatus);
        Assert.True(session.CanRetryAnalysis);
        session.Model = "new";
        session.Prompt = "другой вопрос";
        session.SaveSystemPrompt(new SystemPrompt { Name = "два", Text = "другая инструкция" });
        client.RespondImage = null;
        await session.RetryAnalysisAsync();
        await session.RetryAnalysisAsync();
        Assert.Equal(2, client.Calls.Count);
        Assert.Equal(client.Calls[0], client.Calls[1]);
        Assert.Single(rig.Capture.Regions);
        var result = Assert.IsType<AnalysisResult>(session.Result);
        Assert.Same(image, Assert.IsType<AnalysisSource.Screen>(result.Source).Image);
        Assert.Equal(provider, result.Provider);
        Assert.Equal("initial", result.Model);
        Assert.Equal("ответ", result.Text);
        Assert.Equal(stealth ? StealthStatus.Ready : (StealthStatus?)null, session.StealthStatus);
        Assert.False(session.CanRetryAnalysis);
        Assert.Null(session.SavedSummary);
    }

    [Fact]
    public async Task CancelledSelectionKeepsRetryButReplacementScreenshotDropsIt()
    {
        var rig = new Harness();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        rig.Client.Respond = () => throw new ProviderException("сеть");
        await session.SendAsync();
        rig.Picker.Result = null;
        await session.CaptureAsync(true);
        Assert.True(session.CanRetryAnalysis);
        await session.CaptureAsync(false);
        Assert.False(session.CanRetryAnalysis);
        await session.RetryAnalysisAsync();
        Assert.Single(rig.Client.Calls);
        Assert.Null(session.ErrorMessage);
    }

    [Fact]
    public async Task MissingProfileKeyCanBeFixedWithoutLosingRetryOrChangingScreenshotProvider()
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = true;
        var session = rig.Create();
        var entry = RecordingEntry.FromCapt(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(),
            "2026-12-18_15-00-00_000_123.wav"));
        await session.SendProfileTranscriptAsync("текст", entry, new(ApiProvider.Gemini, "model", "задача"));
        Assert.Empty(rig.GeminiClient.TranscriptCalls);
        session.ToggleStealth();
        await session.SelectProviderAsync(ApiProvider.Gemini);
        session.DraftApiKey = "new-key";
        await session.SaveApiKeyAsync();
        await session.SelectProviderAsync(ApiProvider.OpenRouter);
        Assert.True(session.CanRetryAnalysis);
        Assert.Contains("Gemini", session.RetryLabel);
        Assert.Empty(rig.GeminiClient.TranscriptCalls);
        await session.RetryAnalysisAsync();
        Assert.Equal("new-key", Assert.Single(rig.GeminiClient.TranscriptCalls).Key);
        Assert.Equal(ApiProvider.OpenRouter, session.Provider);
        Assert.Null(session.RetryLabel);
    }

    [Fact]
    public async Task ProfileRetryReloadsCredentialsAndKeepsSourceEvenWhenSummaryCannotBeSaved()
    {
        var rig = new Harness();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        session.DraftApiKey = "draft";
        await session.CaptureAsync(false);
        var screen = session.Screenshot;
        var entry = RecordingEntry.FromCapt(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(),
            "2026-12-18_15-00-00_000_123.wav"));
        var target = new TranscriptTarget(ApiProvider.Gemini, "text-model", "тезисы");
        rig.GeminiKeys.Save("old");
        rig.GeminiClient.Respond = () => throw new ProviderException("сбой");
        await session.SendProfileTranscriptAsync("фразы", entry, target);
        Assert.True(session.CanRetryAnalysis);
        rig.GeminiKeys.Save("updated");
        rig.GeminiClient.Respond = () => "конспект";
        await session.RetryAnalysisAsync();

        Assert.Equal(("фразы", "тезисы", "text-model", "updated"), rig.GeminiClient.TranscriptCalls.Last());
        Assert.Equal(ApiProvider.OpenRouter, session.Provider);
        Assert.Equal("draft", session.DraftApiKey);
        Assert.Equal("sk-test", session.ApiKey);
        Assert.Same(screen, session.Screenshot);
        Assert.Equal(ApiProvider.Gemini, session.Result!.Provider);
        Assert.Same(entry, Assert.IsType<AnalysisSource.Transcript>(session.Result.Source).Recording);
        Assert.NotNull(session.SummaryError);
        Assert.False(session.CanRetryAnalysis);
        session.RecordingRemoved(entry);
        Assert.Null(session.Result);
        await session.SendAsync();
        session.RecordingRemoved(entry);
        Assert.Same(screen, Assert.IsType<AnalysisSource.Screen>(session.Result!.Source).Image);
        Assert.Null(session.SummaryError);
    }
}
