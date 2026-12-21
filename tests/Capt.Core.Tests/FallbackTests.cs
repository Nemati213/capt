using Capt.Core;

namespace Capt.Core.Tests;

public class FallbackTests
{
    private static async Task<(Harness Rig, CaptureSession Session)> FailedAsync(bool stealth, bool combined = false)
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = stealth;
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        session.Model = "main";
        session.FallbackModel = " backup ";
        session.Prompt = "previous question";
        session.AnswerLength = AnswerLength.Short;
        session.SaveSystemPrompt(new SystemPrompt { Name = "old", Text = "previous instruction" });
        await session.CaptureAsync(false);
        rig.Client.Respond = () => throw new ProviderException("unavailable");
        if (combined)
        {
            await session.CaptureAsync(false);
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "2026-12-19_10-00-00_000_123.wav");
            session.BufferTranscript(new(RecordingEntry.FromCapt(path), "previous text", false));
            await session.FlushAsync(session.ManualTarget, () => { });
        }
        else await session.SendAsync();
        Assert.Single(rig.Client.Calls);
        Assert.True(session.CanRetryWithFallback);
        rig.Client.Respond = () => "answer";
        return (rig, session);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConsentRequiredAndFallbackReplaysOnlyFrozenInput(bool stealth)
    {
        var (rig, session) = await FailedAsync(stealth, combined: true);
        await session.CaptureAsync(false);
        var fresh = session.Screenshot;
        session.Prompt = "new question";
        session.AnswerLength = AnswerLength.Long;
        session.SaveSystemPrompt(new SystemPrompt { Name = "new", Text = "new instruction" });
        var starts = 0;
        await session.RetryWithFallbackAsync(offer =>
        {
            Assert.Equal(new FallbackOffer(ApiProvider.OpenRouter, "main", "backup", 2, 1, false), offer);
            return false;
        }, () => starts++);
        Assert.Single(rig.Client.Calls);
        Assert.Equal(0, starts);
        Assert.True(session.CanRetryAnalysis);
        await session.RetryWithFallbackAsync(_ => true, () => starts++);
        Assert.Equal(1, starts);
        Assert.Equal(2, rig.Client.Calls.Count);
        var original = rig.Client.Calls[0];
        Assert.Equal((original.Prompt, original.System, "backup", original.Key), rig.Client.Calls[1]);
        Assert.Contains("previous text", original.Prompt);
        Assert.Equal(rig.Client.Batches[0].Images, rig.Client.Batches[1].Images);
        Assert.Equal(AnswerLength.Short, rig.Client.Options[1]?.Length);
        Assert.Same(fresh, Assert.Single(session.Buffer.Screenshots));
        Assert.Empty(session.Buffer.Transcripts);
        Assert.Equal("backup", session.Result?.Model);
        Assert.Equal("main", session.Model);
        Assert.False(session.CanRetryAnalysis);
        Assert.False(session.CanRetryWithFallback);
        await session.SendAsync();
        Assert.Equal("main", rig.Client.Calls[^1].Model);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task InvalidOrUnavailableFallbackPreservesOriginalRetry(bool stealth, bool unsupported)
    {
        var (rig, session) = await FailedAsync(stealth, combined: true);
        rig.Client.Respond = () => throw (unsupported
            ? new RequestValidationException("not supported") : new ProviderException("failed"));
        await session.RetryWithFallbackAsync(_ => true);
        Assert.Equal(2, rig.Client.Calls.Count);
        Assert.Empty(session.Buffer.Screenshots);
        Assert.Empty(session.Buffer.Transcripts);
        Assert.True(session.CanRetryAnalysis);
        rig.Client.Respond = () => "ok";
        await session.RetryAnalysisAsync();
        Assert.Equal(3, rig.Client.Batches.Count);
        Assert.Equal(rig.Client.Calls[0], rig.Client.Calls[2]);
        Assert.Equal(rig.Client.Batches[0].Images, rig.Client.Batches[2].Images);
        Assert.Equal("main", session.Result?.Model);
        Assert.False(session.CanRetryWithFallback);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReentrantAndRepeatedClicksDoNotQueueMoreRequests(bool stealth)
    {
        var (rig, session) = await FailedAsync(stealth);
        var pending = new TaskCompletionSource<string>();
        rig.Client.RespondImage = token => pending.Task.WaitAsync(token);
        var confirmations = 0;
        bool Confirm(FallbackOffer _)
        {
            confirmations++;
            return true;
        }
        var sending = session.RetryWithFallbackAsync(offer =>
        {
            Assert.True(session.RetryWithFallbackAsync(Confirm).IsCompletedSuccessfully);
            return Confirm(offer);
        });
        await session.RetryWithFallbackAsync(Confirm);
        await session.RetryAnalysisAsync();
        Assert.Equal(1, confirmations);
        Assert.Equal(2, rig.Client.Calls.Count);
        Assert.Equal(0, session.WaitingCount);
        session.CancelAnalysis();
        await sending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(session.Result);
        Assert.True(session.CanRetryAnalysis);
        rig.Client.RespondImage = null;
        await session.RetryAnalysisAsync();
        Assert.Equal("main", session.Result?.Model);
    }

    [Fact]
    public async Task DisabledDuplicateOrChangedModelDoesNotSend()
    {
        var (rig, session) = await FailedAsync(false);
        foreach (var value in new[] { "", "  ", " MAIN " })
        {
            session.FallbackModel = value;
            Assert.False(session.CanRetryWithFallback);
            await session.RetryWithFallbackAsync(_ => throw new InvalidOperationException());
        }
        session.FallbackModel = "backup";
        await session.RetryWithFallbackAsync(_ => { session.FallbackModel = "other"; return true; });
        Assert.Single(rig.Client.Calls);
        Assert.True(session.CanRetryAnalysis);
    }

    [Fact]
    public async Task ConsentExpiresWhenSameRequestFailsAgainWhileDialogIsOpen()
    {
        var (rig, session) = await FailedAsync(false);
        rig.Client.Respond = () => throw new ProviderException("again");
        await session.RetryWithFallbackAsync(_ =>
        {
            Assert.True(session.RetryAnalysisAsync().IsCompletedSuccessfully);
            return true;
        });
        Assert.Equal(2, rig.Client.Calls.Count);
        Assert.All(rig.Client.Calls, call => Assert.Equal("main", call.Model));
        Assert.True(session.CanRetryWithFallback);
    }

    [Fact]
    public async Task ProfileTextUsesItsOwnProviderEvenIfScreenshotSettingsDiffer()
    {
        var rig = new Harness();
        rig.GeminiKeys.Save("other-key");
        rig.Settings.Current.GeminiFallbackModel = "gemini-backup";
        var session = rig.Create();
        session.FallbackModel = "router-backup";
        rig.GeminiClient.Respond = () => throw new ProviderException("failed");
        var target = new TranscriptTarget(ApiProvider.Gemini, "gemini-primary", "instruction");
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "2026-12-19_10-00-00_000_123.wav");
        await session.SendProfileTranscriptAsync("text", RecordingEntry.FromCapt(path), target);
        rig.GeminiClient.Respond = () => "ok";
        await session.RetryWithFallbackAsync(offer =>
        {
            Assert.Equal(ApiProvider.Gemini, offer.Provider);
            Assert.Equal("gemini-backup", offer.Model);
            return true;
        });
        Assert.Equal(("text", "instruction", "gemini-backup", "other-key"), rig.GeminiClient.TranscriptCalls[1]);
        Assert.Empty(rig.Client.TranscriptCalls);
        Assert.Equal(ApiProvider.OpenRouter, session.Provider);
        Assert.Equal(ApiProvider.Gemini, session.Result?.Provider);
        Assert.Equal("router-backup", session.FallbackModel);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedStreamUsesActualModelAndOrdinaryRetryStillUsesPrimary(bool stealth)
    {
        var (rig, session) = await FailedAsync(stealth);
        rig.Client.Stream = (stream, _) =>
        {
            stream!.Append("partial");
            throw new ProviderException("offline");
        };
        await session.RetryWithFallbackAsync(_ => true);
        Assert.Equal(AnswerEnd.Interrupted, session.Result?.End);
        Assert.Equal("backup", session.Result?.Model);
        Assert.True(session.CanRetryWithFallback);
        rig.Client.Stream = null;
        await session.RetryAnalysisAsync();
        Assert.Equal("main", session.Result?.Model);
        Assert.Equal(AnswerEnd.Complete, session.Result?.End);
    }

    [Fact]
    public async Task CancellationAloneDoesNotOfferAnotherModel()
    {
        var rig = new Harness();
        var session = rig.Create();
        session.FallbackModel = "other";
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        rig.Client.RespondImage = token => new TaskCompletionSource<string>().Task.WaitAsync(token);
        var sending = session.SendAsync();
        session.CancelAnalysis();
        await sending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(session.CanRetryWithFallback);
        Assert.True(session.CanRetryAnalysis);
    }

    [Fact]
    public async Task SplitTranscriptKeepsIndependentCheckpointsPerModel()
    {
        var rig = new Harness();
        var session = rig.Create();
        session.Model = "main";
        session.FallbackModel = "backup";
        session.AllowTranscriptSplitting = true;
        var text = new string('a', TranscriptAnalysis.PartSize) + "second";
        rig.Client.Respond = () => rig.Client.TranscriptCalls.Count switch
        {
            1 => "main notes", 3 => "backup notes", 5 => "more main notes", 6 => "done",
            _ => throw new ProviderException("failure")
        };
        await session.SendTranscriptAsync(text);
        await session.RetryWithFallbackAsync(offer => offer.MaySplit);
        await session.RetryAnalysisAsync();
        var calls = rig.Client.TranscriptCalls;
        Assert.Equal(6, calls.Count);
        Assert.Equal(calls[0].Text, calls[2].Text);
        Assert.Equal("backup", calls[3].Model);
        Assert.Equal("second", calls[4].Text);
        Assert.Equal("main notes\n\nmore main notes", calls[5].Text);
        Assert.Equal("done", session.Answer);
    }
}
