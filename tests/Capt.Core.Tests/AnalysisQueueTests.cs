using Capt.Core;

namespace Capt.Core.Tests;

public class AnalysisQueueTests
{
    [Fact]
    public async Task BusyProviderDoesNotDelayCaptureAndManualSendsFreezeTheirInputs()
    {
        var rig = new Harness();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        var pending = new TaskCompletionSource<string>();
        var events = new List<string>();
        var images = new List<Screenshot>();
        session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(session.Result) && session.Result?.Source is AnalysisSource.Screen shot)
                images.Add(shot.Image);
        };
        rig.Client.RespondText = _ =>
        {
            var text = rig.Client.TranscriptCalls.Last().Text;
            events.Add(text);
            return text == "first" ? pending.Task : Task.FromResult("done");
        };
        rig.Client.RespondImage = _ =>
        {
            events.Add(rig.Client.Calls.Last().Prompt);
            return Task.FromResult("image");
        };

        var first = session.SendTranscriptAsync("first");
        Assert.True(CaptAction.CaptureRegion.IsEnabled(session));
        Assert.True(await session.CaptureAsync(true));
        var one = session.Screenshot!;
        Assert.Empty(rig.Client.Calls);
        session.Prompt = "one";
        var second = session.SendAsync();
        Assert.False(session.CanSend);
        await session.SendAsync();
        var third = session.SendTranscriptAsync("third");
        Assert.True(await session.CaptureAsync(false));
        var two = session.Screenshot!;
        session.Prompt = "two";
        var fourth = session.SendAsync();
        session.Prompt = "changed";
        Assert.Equal(3, session.WaitingCount);
        Assert.False(session.CanChangeProvider);
        Assert.Equal(["first"], events);
        pending.SetResult("start");
        await Task.WhenAll(first, second, third, fourth).WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(["first", "one", "third", "two"], events);
        Assert.Equal([one, two], images);
        Assert.True(session.IsIdle);
        Assert.False(session.HasWaiting);
    }

    [Fact]
    public async Task RepeatedCommandsDoNotChargeTwiceAndTheAnswerViewRetainsBothResults()
    {
        var rig = new Harness();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        var gate = new TaskCompletionSource<string>();
        rig.Client.RespondText = _ => rig.Client.TranscriptCalls.Count == 1
            ? gate.Task : Task.FromResult("**Второй** ответ");
        var first = session.SendTranscriptAsync("один");
        await session.SendTranscriptAsync("один");
        var next = session.SendTranscriptAsync("два");
        await session.SendTranscriptAsync("два");
        Assert.Equal(1, session.WaitingCount);
        gate.SetResult("Первый `ответ`");
        await Task.WhenAll(first, next).WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(["один", "два"], rig.Client.TranscriptCalls.Select(c => c.Text));
        Assert.Contains("Первый ответ", session.ResultText);
        Assert.Contains("Второй ответ", session.ResultText);
        await session.SendTranscriptAsync("два");
        Assert.Equal(3, rig.Client.TranscriptCalls.Count);
        Assert.Equal("Второй ответ", session.ResultText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedOrCancelledImageDoesNotBlockTextOrLoseRetry(bool cancel)
    {
        var rig = new Harness();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        var image = session.Screenshot;
        var pending = new TaskCompletionSource<string>();
        rig.Client.RespondImage = _ => pending.Task;
        var first = session.SendAsync();
        var second = session.SendTranscriptAsync("дальше");
        if (cancel)
        {
            session.CancelAnalysis();
            pending.SetResult("устаревший ответ");
        }
        else pending.SetException(new ProviderException("лимит"));
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains(cancel ? "отменён" : "лимит", session.QueueNotice);
        Assert.IsType<AnalysisSource.Transcript>(session.Result!.Source);
        Assert.Null(session.ErrorMessage);
        Assert.True(session.CanRetryAnalysis);
        rig.Client.RespondImage = null;
        await session.RetryAnalysisAsync();
        Assert.Same(image, Assert.IsType<AnalysisSource.Screen>(session.Result!.Source).Image);
        Assert.Equal(2, rig.Client.Calls.Count);
        Assert.Single(rig.Client.TranscriptCalls);
        Assert.Null(session.QueueNotice);
    }

    [Fact]
    public async Task SecondCaptureTakesItsOwnFrameImmediatelyAndCanBeWithdrawnBeforeSending()
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = true;
        rig.Settings.Current.ActiveProfile.AutoSendScreenshots = true;
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        var gate = new TaskCompletionSource<string>();
        rig.Client.RespondImage = _ => gate.Task;
        var active = session.CaptureAsync(false);
        var firstImage = session.Screenshot;
        var waiting = session.CaptureAsync(true);
        Assert.NotSame(firstImage, session.Screenshot);
        Assert.Equal(2, rig.Capture.Regions.Count);
        Assert.Single(rig.Client.Calls);
        Assert.Equal(1, session.WaitingCount);
        session.CancelWaiting();
        await waiting.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(session.CanCancelAnalysis);
        gate.SetResult("Ответ на первый снимок");
        await active.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Single(rig.Client.Calls);
        Assert.Same(firstImage, Assert.IsType<AnalysisSource.Screen>(session.Result!.Source).Image);
        Assert.Equal(StealthStatus.Ready, session.StealthStatus);
    }

    [Fact]
    public async Task CaptureFailureDoesNotStealTheActiveRequest()
    {
        var rig = new Harness();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        var gate = new TaskCompletionSource<string>();
        rig.Client.RespondText = _ => gate.Task;
        var running = session.SendTranscriptAsync("текст");
        rig.Capture.Error = CaptureException.DisplayUnavailable();
        await session.CaptureAsync(false);
        Assert.True(session.IsSending);
        Assert.True(session.CanCancelAnalysis);
        Assert.Contains("снимок", session.QueueNotice);
        gate.SetResult("ответ по тексту");
        await running;
        Assert.Equal("ответ по тексту", session.Answer);
        Assert.Null(session.ErrorMessage);
    }

    [Fact]
    public async Task ShutdownDiscardsPendingJobsAndLateResponses()
    {
        var rig = new Harness();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        var pending = new TaskCompletionSource<string>();
        rig.Client.RespondText = _ => pending.Task;
        var first = session.SendTranscriptAsync("active");
        var waiting = Enumerable.Range(0, CaptureSession.MaxWaiting)
            .Select(i => session.SendTranscriptAsync($"text {i}")).ToArray();
        Assert.Equal(CaptureSession.MaxWaiting, session.WaitingCount);
        Assert.False(session.CanQueueText);
        session.StopAnalysis();
        await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(session.HasWaiting);
        pending.SetResult("late");
        await first;
        Assert.Null(session.Answer);
        Assert.False(session.CanCapture);
        await session.SendTranscriptAsync("too late");
        Assert.Single(rig.Client.TranscriptCalls);
    }

    [Fact]
    public async Task RemovingAWaitingRecordingPreservesOtherJobsAndActiveToken()
    {
        var rig = new Harness();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        var pending = new TaskCompletionSource<string>();
        rig.Client.RespondImage = _ => pending.Task;
        await session.CaptureAsync(false);
        var active = session.SendAsync();
        var entry = RecordingEntry.FromCapt(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(),
            "2026-12-18_15-00-00_000_123.wav"));
        var deleted = session.SendTranscriptAsync("deleted", entry);
        var retained = session.SendTranscriptAsync("kept");
        Assert.True(session.CanRemoveRecording(entry));
        session.RecordingRemoved(entry);
        await deleted.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, session.WaitingCount);
        Assert.True(session.CanCancelAnalysis);
        pending.SetResult("ok");
        await Task.WhenAll(active, retained).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("kept", Assert.Single(rig.Client.TranscriptCalls).Text);
    }
}
