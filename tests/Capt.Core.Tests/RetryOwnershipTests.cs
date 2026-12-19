using Capt.Core;

namespace Capt.Core.Tests;

/// <summary>Stage 8.7: a manual send owns its attachments until it succeeds, and a retry replays only them.</summary>
public sealed class RetryOwnershipTests
{
    private static RecordingEntry Entry(string time) =>
        RecordingEntry.FromCapt(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), $"2026-12-19_{time}_000_123.wav"));

    private static async Task<(Harness Rig, CaptureSession Session, Screenshot[] Shots)> FailedSendAsync(
        bool stealth, params BufferedTranscript[] texts)
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = stealth;
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        await session.CaptureAsync(true);
        var shots = session.Buffer.Screenshots.ToArray();
        foreach (var text in texts) session.BufferTranscript(text);
        rig.Client.Respond = () => throw new ProviderException("Сервис недоступен");
        await session.FlushAsync(session.ManualTarget, () => { });
        rig.Client.Respond = () => "ответ";
        return (rig, session, shots);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryAfterProviderFailureSendsOnlyTheOriginalAttachments(bool stealth)
    {
        var entry = Entry("10-00-00");
        var (rig, session, old) = await FailedSendAsync(stealth, new BufferedTranscript(entry, "старый текст", false));
        Assert.Equal("Сервис недоступен", session.ErrorMessage);
        Assert.Empty(session.Buffer.Screenshots);
        Assert.Empty(session.Buffer.Transcripts);
        Assert.True(session.CanRetryAnalysis);
        Assert.Equal("Повторить запрос · снимки 2 · тексты 1 · OpenRouter", session.RetryLabel);

        // New input after the failure must neither drop the retry nor leak into it.
        await session.CaptureAsync(false);
        var fresh = session.Screenshot!;
        session.BufferTranscript(new BufferedTranscript(entry, "новый текст", false));
        session.ToggleStealth();
        Assert.True(session.CanRetryAnalysis);

        await session.RetryAnalysisAsync();
        var (images, prompt) = rig.Client.Batches[^1];
        Assert.Equal(old, images);
        Assert.Contains("старый текст", prompt);
        Assert.DoesNotContain("новый текст", prompt);
        Assert.Equal("ответ", session.Answer);
        Assert.False(session.CanRetryAnalysis);
        Assert.Same(fresh, Assert.Single(session.Buffer.Screenshots));
        Assert.Equal("новый текст", Assert.Single(session.Buffer.Transcripts).Text);
    }

    [Fact]
    public async Task SuccessReleasesTheSubmittedAttachmentsAndKeepsThoseAddedMeanwhile()
    {
        var rig = new Harness();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        await session.CaptureAsync(false);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Client.RespondImage = _ => reply.Task;
        var send = session.FlushAsync(session.ManualTarget, () => { });
        Assert.Empty(session.Buffer.Screenshots);
        await session.CaptureAsync(false);
        var fresh = session.Screenshot!;
        reply.SetResult("готово");
        await send;
        Assert.Equal(2, Assert.Single(rig.Client.Batches).Images.Length);
        Assert.Same(fresh, Assert.Single(session.Buffer.Screenshots));
        Assert.False(session.CanRetryAnalysis);
        Assert.Null(session.QueueNotice);
    }

    [Fact]
    public async Task CancelledSendKeepsItsAttachmentsForAnExplicitRetry()
    {
        var rig = new Harness();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        var shot = session.Screenshot!;
        rig.Client.RespondImage = ct => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => "поздно", TaskScheduler.Default);
        var send = session.FlushAsync(session.ManualTarget, () => { });
        session.CancelAnalysis();
        await send;
        Assert.Null(session.Result);
        Assert.True(session.CanRetryAnalysis);
        Assert.Empty(session.Buffer.Screenshots);
        rig.Client.RespondImage = null;
        await session.RetryAnalysisAsync();
        Assert.Equal(2, rig.Client.Calls.Count);
        Assert.Same(shot, Assert.IsType<AnalysisSource.Screen>(session.Result!.Source).Image);
    }

    [Fact]
    public async Task ANewSeriesReturnsTheFailedAttachmentsToTheBufferWithoutSendingThem()
    {
        var (rig, session, old) = await FailedSendAsync(false);
        await session.CaptureAsync(false);
        var fresh = session.Screenshot!;
        await session.FlushAsync(session.ManualTarget, () => { });
        Assert.Same(fresh, Assert.Single(rig.Client.Batches[^1].Images));
        Assert.False(session.CanRetryAnalysis);
        Assert.Equal(old, session.Buffer.Screenshots);
        Assert.Contains("возвращены в буфер", session.QueueNotice);
    }

    [Fact]
    public async Task ChangingTheProviderReturnsTheFailedAttachmentsToTheBuffer()
    {
        var (_, session, old) = await FailedSendAsync(false);
        await session.SelectProviderAsync(ApiProvider.Gemini);
        Assert.False(session.CanRetryAnalysis);
        Assert.Equal(old, session.Buffer.Screenshots);
    }

    [Fact]
    public async Task DeletingARecordingKeepsTheFailedRequestsScreenshotsAndOtherText()
    {
        var one = Entry("10-00-01");
        var two = Entry("10-00-02");
        var (rig, session, old) = await FailedSendAsync(false,
            new BufferedTranscript(one, "первая запись"), new BufferedTranscript(two, "вторая запись"));
        Assert.True(session.CanRetryAnalysis);
        session.RecordingRemoved(one);
        Assert.False(session.CanRetryAnalysis);
        Assert.Equal(old, session.Buffer.Screenshots);
        Assert.Equal("вторая запись", Assert.Single(session.Buffer.Transcripts).Text);
        Assert.Single(rig.Client.Calls);
    }

    [Fact]
    public async Task SilenceWithoutAttachmentsNeitherSendsNorDropsTheRetry()
    {
        var (rig, session, _) = await FailedSendAsync(false);
        var entry = Entry("10-00-03");
        await session.FlushAsync(session.ManualTarget, () => { }, entry, Task.FromResult(new SpeechFragment("")));
        var marker = new TaskCompletionSource<SpeechFragment>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = session.FlushAsync(session.ManualTarget, () => { }, entry, marker.Task);
        marker.SetResult(new SpeechFragment(" "));
        await pending;
        Assert.Single(rig.Client.Calls);
        Assert.Empty(rig.Client.TranscriptCalls);
        Assert.True(session.CanRetryAnalysis);
        Assert.Empty(session.Buffer.Screenshots);
    }

    [Fact]
    public async Task ShutdownDiscardsTheFailedRequestWithoutSendingIt()
    {
        var (rig, session, _) = await FailedSendAsync(true);
        session.StopAnalysis();
        Assert.False(session.CanRetryAnalysis);
        await session.RetryAnalysisAsync();
        Assert.Single(rig.Client.Calls);
        Assert.Empty(session.Buffer.Screenshots);
    }
}
