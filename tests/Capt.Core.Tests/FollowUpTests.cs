using Capt.Core;

namespace Capt.Core.Tests;

public class FollowUpTests
{
    private static RecordingEntry Entry() => RecordingEntry.FromCapt(Path.Combine(Path.GetTempPath(),
        Guid.NewGuid().ToString(), "2026-12-19_10-00-00_000_123.wav"));

    private static async Task<(Harness Rig, CaptureSession Session, FollowUpMenu Menu)> Ready(bool stealth = false)
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = stealth;
        var session = rig.Create();
        Assert.Null(session.GetFollowUpMenu());
        await session.LoadApiKeyIfNeededAsync();
        session.Prompt = "original";
        session.Model = "initial";
        rig.Client.Respond = () => "first";
        await session.CaptureAsync(false);
        await session.SendAsync();
        return (rig, session, Assert.IsType<FollowUpMenu>(session.GetFollowUpMenu()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChainUsesOnlyLastAnswerAndNeverConsumesNewAttachments(bool stealth)
    {
        var (rig, session, menu) = await Ready(stealth);
        Assert.Equal(["Короче", "Подробнее", "Другой вариант", "Переведи", "Объясни проще", "Продолжи", "Приведи пример", "Проверь ответ"],
            menu.Commands.Select(c => c.Name));
        var shot = Assert.IsType<AnalysisSource.Screen>(session.Result!.Source).Image;
        session.Prompt = "later question";
        session.Model = "later";
        await session.CaptureAsync(false);
        var fresh = session.Screenshot;
        session.BufferTranscript(new(Entry(), "later text", false));
        rig.Client.Respond = () => "second";
        await session.FollowUpAsync(menu.Id, menu.Commands[1]);
        var next = Assert.IsType<FollowUpMenu>(session.GetFollowUpMenu());
        Assert.NotEqual(menu.Id, next.Id);
        Assert.Equal(new FollowUpTurn("first", menu.Commands[1].Text), rig.Client.Options[^1]?.FollowUp);
        await session.FollowUpAsync(menu.Id, menu.Commands[2]); // stale picker
        await session.FollowUpAsync(next.Id, next.Commands[3]);
        Assert.Equal(3, rig.Client.Calls.Count);
        Assert.Equal(new FollowUpTurn("second", next.Commands[3].Text), rig.Client.Options[^1]?.FollowUp);
        Assert.All(rig.Client.Batches, b =>
        {
            Assert.Same(shot, Assert.Single(b.Images));
            Assert.Equal("original", b.Prompt);
        });
        Assert.Equal("initial", session.Result?.Model);
        Assert.Same(fresh, Assert.Single(session.Buffer.Screenshots));
        Assert.Equal("later text", Assert.Single(session.Buffer.Transcripts).Text);
        var result = session.Result;
        session.ResetFollowUp();
        Assert.Same(result, session.Result);
        Assert.Null(session.GetFollowUpMenu());
        Assert.Same(fresh, Assert.Single(session.Buffer.Screenshots));
        await session.SendAsync();
        Assert.Null(rig.Client.Options[^1]?.FollowUp);
        Assert.Equal("later", rig.Client.Calls[^1].Model);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CombinedRequestKeepsOriginalSpeechAndDeletingRecordingClearsContext(bool stealth)
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = stealth;
        var session = rig.Create();
        var entry = Entry();
        await session.CaptureAsync(false);
        await session.CaptureAsync(false);
        session.Prompt = "question";
        session.BufferTranscript(new(entry, "saved", false));
        await session.FlushAsync(session.ManualTarget, () => { }, entry, Task.FromResult(new SpeechFragment("marked")));
        var menu = Assert.IsType<FollowUpMenu>(session.GetFollowUpMenu());
        Assert.Equal(2, menu.Images);
        Assert.Equal(2, menu.Texts);
        session.BufferTranscript(new(entry, "fresh", false));
        await session.FollowUpAsync(menu.Id, menu.Commands[4]);
        Assert.Equal(rig.Client.Batches[0].Images, rig.Client.Batches[1].Images);
        Assert.Equal(rig.Client.Calls[0], rig.Client.Calls[1]);
        Assert.Contains("marked", rig.Client.Calls[1].Prompt);
        Assert.Equal("fresh", Assert.Single(session.Buffer.Transcripts).Text);
        session.RecordingRemoved(entry);
        Assert.Null(session.GetFollowUpMenu());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResetOrProfileSwitchDuringFollowUpInvalidatesLateCompletion(bool changeProfile)
    {
        var (rig, session, menu) = await Ready();
        var reply = new TaskCompletionSource<string>();
        rig.Client.RespondImage = _ => reply.Task;
        var run = session.FollowUpAsync(menu.Id, menu.Commands[0]);
        Assert.False(session.CanFollowUp);
        await session.FollowUpAsync(menu.Id, menu.Commands[0]);
        Assert.Equal(2, rig.Client.Calls.Count);
        if (changeProfile)
        {
            var id = rig.Settings.Current.ActiveProfileId;
            rig.Settings.Update(s => s.AddProfile("other"));
            session.RefreshBufferProfile();
            Assert.False(session.HasFollowUpContext);
            rig.Settings.Update(s => s.ActiveProfileId = id);
            session.RefreshBufferProfile();
        }
        else session.ResetFollowUp();
        reply.SetResult("late");
        await run;
        Assert.False(session.HasFollowUpContext);
        Assert.False(session.CanRetryAnalysis);
    }

    [Fact]
    public async Task QueuedResponsesFromPreviousProfileCannotBecomeContext()
    {
        var (rig, session, menu) = await Ready(true);
        var reply = new TaskCompletionSource<string>();
        rig.Client.RespondText = _ => reply.Task;
        var first = session.SendTranscriptAsync("one");
        var second = session.SendTranscriptAsync("two");
        rig.Settings.Current.AddProfile("second");
        session.RefreshBufferProfile();
        reply.SetResult("previous profile");
        await Task.WhenAll(first, second);
        Assert.Null(session.GetFollowUpMenu());
        await session.FollowUpAsync(menu.Id, menu.Commands[0]);
        Assert.Empty(rig.Client.Batches);
        await session.SendTranscriptAsync("current");
        Assert.True(session.CanFollowUp);
    }

    [Fact]
    public async Task FailurePreservesRetryAndFallbackWithOnlyTheChosenTurn()
    {
        var (rig, session, menu) = await Ready();
        session.FallbackModel = "reserve";
        rig.Client.Respond = () => throw new ProviderException("offline");
        await session.FollowUpAsync(menu.Id, menu.Commands[0]);
        Assert.True(session.CanRetryAnalysis);
        Assert.True(session.CanRetryWithFallback);
        Assert.Contains("уточнение", session.RetryLabel);
        await session.CaptureAsync(false);
        var fresh = session.Screenshot;
        Assert.True(session.CanRetryWithFallback);
        var before = rig.Client.Options[^1]!.FollowUp;
        rig.Client.Respond = () => "fallback result";
        await session.RetryWithFallbackAsync(offer => offer.Images == 1 && offer.Texts == 0);
        Assert.Equal(before, rig.Client.Options[^1]?.FollowUp);
        var next = Assert.IsType<FollowUpMenu>(session.GetFollowUpMenu());
        Assert.Same(fresh, Assert.Single(session.Buffer.Screenshots));
        Assert.Equal("reserve", next.Model);
        await session.FollowUpAsync(next.Id, next.Commands[3]);
        Assert.Equal("reserve", rig.Client.Calls[^1].Model);
        Assert.Equal("fallback result", rig.Client.Options[^1]?.FollowUp?.Answer);
        Assert.Equal("initial", session.Model);
    }

    [Fact]
    public async Task CancelledFollowUpCanBeForgottenWithoutSendingAgain()
    {
        var (rig, session, menu) = await Ready();
        rig.Client.RespondImage = token => new TaskCompletionSource<string>().Task.WaitAsync(token);
        var task = session.FollowUpAsync(menu.Id, menu.Commands[1]);
        session.CancelAnalysis();
        await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(session.CanRetryAnalysis);
        session.ResetFollowUp();
        Assert.False(session.CanRetryAnalysis);
        await session.RetryAnalysisAsync();
        Assert.Equal(2, rig.Client.Calls.Count);
    }

    [Fact]
    public async Task TruncationMarkerIsNotSentAndInterruptedReplyDoesNotSeedContext()
    {
        var rig = new Harness();
        var session = rig.Create();
        rig.Client.Stream = (stream, _) => { stream!.Append("part"); throw new ProviderException("network"); };
        await session.SendTranscriptAsync("text");
        Assert.Null(session.GetFollowUpMenu());
        rig.Client.Stream = (stream, _) => { stream!.MarkTruncated(); return Task.FromResult("truncated"); };
        await session.RetryAnalysisAsync();
        var menu = Assert.IsType<FollowUpMenu>(session.GetFollowUpMenu());
        await session.FollowUpAsync(menu.Id, menu.Commands[3]);
        Assert.Equal("truncated", rig.Client.Options[^1]?.FollowUp?.Answer);
    }

    [Fact]
    public async Task ChangingCommandsInvalidatesStaleChoiceAndPersistsOnlyDefinitions()
    {
        var (rig, session, menu) = await Ready();
        var saved = new SystemPrompt { Name = "Example", Text = "Explain with an example." };
        session.SetFollowUps([saved]);
        await session.FollowUpAsync(menu.Id, menu.Commands[0]);
        Assert.Single(rig.Client.Calls);
        saved.Text = "mutated";
        var fresh = Assert.IsType<FollowUpMenu>(session.GetFollowUpMenu());
        await session.FollowUpAsync(fresh.Id, Assert.Single(fresh.Commands));
        Assert.Equal("Explain with an example.", rig.Client.Options[^1]?.FollowUp?.Instruction);
        session.SetFollowUps([]);
        Assert.False(session.CanFollowUp);
        Assert.False(rig.Create().HasFollowUpContext);
    }

    [Fact]
    public void CommandsRoundTripPerProfileWithoutChangingOldShortcutAssignments()
    {
        var folder = Directory.CreateTempSubdirectory("capt-followup-");
        try
        {
            var path = Path.Combine(folder.FullName, "settings.json");
            File.WriteAllText(path, """{"Shortcuts":{"Layout":3,"ToggleRecording":"Ctrl+Alt+W"}}""");
            var store = new JsonSettingsStore(path);
            Assert.Equal("Ctrl+Alt+W", store.Current.Shortcuts.Label(CaptAction.ToggleRecording));
            Assert.Null(store.Current.Shortcuts.Label(CaptAction.PickFollowUp));
            Assert.Equal(8, store.Current.ActiveProfile.FollowUps.Count);
            store.Update(s =>
            {
                s.ActiveProfile.FollowUps = [new SystemPrompt { Name = "Explain", Text = "Example" }];
                s.AddProfile("second").FollowUps.Clear();
            });
            var loaded = new JsonSettingsStore(path).Current;
            Assert.Empty(loaded.ActiveProfile.FollowUps);
            Assert.Equal("Example", Assert.Single(loaded.Profiles[0].FollowUps).Text);
        }
        finally { folder.Delete(true); }
    }
}
