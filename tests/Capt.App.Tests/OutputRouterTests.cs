using System.Windows.Threading;
using Capt.App.Audio;
using Capt.App.UI;
using Capt.Core;

namespace Capt.App.Tests;

public class OutputRouterTests
{
    private sealed class Line : IAnswerLineView
    {
        public string? Text;
        public double Opacity;
        public IReadOnlyList<string> Prepare(string answer) => [answer];
        public void Show(string line, double opacity) => (Text, Opacity) = (line, opacity);
        public void Hide() => Text = null;
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200 && !condition(); attempt++) await Task.Delay(10);
        Assert.True(condition());
    }

    [Theory]
    [InlineData(TextDestination.Window)]
    [InlineData(TextDestination.Taskbar)]
    [InlineData(TextDestination.Overlay)]
    public Task SharedDestinationCanReturnToLiveAndPreviousAnswer(TextDestination target) => UiThread.Run(async () =>
    {
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        settings.Current.ActiveProfile.AutoSendScreenshots = true;
        var fake = new FakeRecording();
        var recording = new RecordingSession(fake.Start, settings: settings, listSources: () => [FakeRecording.Source]);
        recording.Configure(FakeRecording.Source, "ru");
        using var router = new OutputRouter(session, recording, settings);
        router.SetDestination(true, target);
        router.SetDestination(false, target);
        try
        {
            await recording.ToggleAsync();
            Assert.Equal(target, router.Live);
            client.Response = Task.FromResult("Первый");
            await session.CaptureAsync(false);
            Assert.Equal(TextDestination.Hidden, router.Live);
            Assert.Equal(target, router.Answer);
            Assert.Contains("снимку", router.Selected!.Caption);
            fake.Publish!(FakeRecording.Phrase);
            await Dispatcher.Yield(DispatcherPriority.Background);
            router.ToggleLive();
            Assert.Equal(target, router.Live);
            Assert.Equal(TextDestination.Hidden, router.Answer);
            Assert.Contains(FakeRecording.Phrase.Text, recording.CurrentTranscript);

            client.Response = Task.FromResult("Второй");
            await session.CaptureAsync(false);
            var original = session.Result;
            Assert.True(router.CanGoBack);
            router.ShowAnswer(true);
            Assert.Equal("Первый", router.Selected!.Text);
            router.ShowAnswer(true);
            Assert.Equal("Второй", router.Selected!.Text);
            router.SetDestination(true, TextDestination.Hidden);
            Assert.Equal(TextDestination.Hidden, router.Live);
            Assert.Equal(target, router.Answer);
            Assert.Same(original, session.Result);
            Assert.Equal(0, fake.Stops);
            session.ToggleStealth();
            Assert.False(router.CanGoBack);
            Assert.Null(router.Selected);
            Assert.Equal(TextDestination.Hidden, router.Answer);
            Assert.Equal(RecordingPhase.Recording, recording.Phase);
        }
        finally { await recording.FinishAsync(); }
    });

    [Theory]
    [InlineData(TextDestination.Taskbar, TextDestination.Overlay)]
    [InlineData(TextDestination.Overlay, TextDestination.Taskbar)]
    public Task HidingStopsPendingAndActiveTextButRetainsNewSpeechAndAnswers(
        TextDestination liveTarget, TextDestination answerTarget) => UiThread.Run(async () =>
    {
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        settings.Current.ActiveProfile.AutoSendScreenshots = true;
        var fake = new FakeRecording();
        var recording = new RecordingSession(fake.Start, settings: settings, listSources: () => [FakeRecording.Source]);
        recording.Configure(FakeRecording.Source, "ru");
        using var button = new StatusButton(session, settings, TimeSpan.FromMinutes(1));
        using var router = new OutputRouter(session, recording, settings);
        router.SetDestination(true, liveTarget);
        router.SetDestination(false, answerTarget);
        var live = new Line();
        var answer = new Line();
        var line = new StealthAnswerLine(answer, settings);
        using var display = new ProfileDisplay(router, recording, settings, button, line, live);
        try
        {
            await recording.ToggleAsync();
            fake.Publish!(FakeRecording.Phrase);
            await Dispatcher.Yield(DispatcherPriority.Background);
            await session.CaptureAsync(false);
            Assert.True(button.IsAutoStartPending || answer.Text is not null);
            router.SetHidden(true);
            Assert.Null(live.Text);
            Assert.Null(answer.Text);
            Assert.Null(button.ScrollingText);
            Assert.False(button.IsAutoStartPending);
            client.Response = Task.FromResult("Поздний ответ");
            await session.CaptureAsync(false);
            fake.Publish(FakeRecording.Phrase with { Text = "Новая фраза" });
            await Dispatcher.Yield(DispatcherPriority.Background);
            button.Toggle();
            router.ShowAnswer();
            Assert.Null(button.ScrollingText);
            Assert.False(button.IsAutoStartPending);
            Assert.Null(live.Text);
            Assert.Null(answer.Text);
            Assert.Equal(TextDestination.Hidden, router.Answer);
            Assert.Equal(TextDestination.Hidden, router.Live);
            Assert.Contains("Новая фраза", recording.CurrentTranscript);
            Assert.Equal(0, fake.Stops);
            var result = session.Result;
            router.SetHidden(false);
            Assert.Equal(liveTarget, router.Live);
            Assert.Equal(answerTarget, router.Answer);
            Assert.Equal("Поздний ответ", router.Selected?.Text);
            Assert.Same(result, session.Result);
            Assert.Contains("Поздний ответ", answer.Text ?? button.ScrollingText);
        }
        finally { line.Dismiss(); await recording.FinishAsync(); }
    });

    [Fact]
    public Task LiveOverlayAndTickerSwitchWithoutSendingAndKeepIndependentStyle() => UiThread.Run(async () =>
    {
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        settings.Current.ActiveProfile.AutoSendScreenshots = true;
        var fake = new FakeRecording();
        var recording = new RecordingSession(fake.Start, settings: settings, listSources: () => [FakeRecording.Source]);
        recording.Configure(FakeRecording.Source, "ru");
        var liveStyle = settings.Current.ActiveProfile.TranscriptOutput;
        liveStyle.Destination = TextDestination.Overlay;
        liveStyle.TextOpacity = 4;
        liveStyle.StatusItemOpacityStep = 7;
        liveStyle.FontSize = 17;
        liveStyle.Tint = TextTint.Mint;
        using var button = new StatusButton(session, settings, TimeSpan.FromMinutes(1));
        using var router = new OutputRouter(session, recording, settings);
        var live = new Line();
        var answer = new Line();
        var line = new StealthAnswerLine(answer, settings);
        using var display = new ProfileDisplay(router, recording, settings, button, line, live);
        try
        {
            await recording.ToggleAsync();
            fake.Publish!(FakeRecording.Phrase);
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.StartsWith("Речь · ", live.Text);
            Assert.Equal(0.4, live.Opacity);
            router.SetDestination(true, TextDestination.Taskbar);
            Assert.Null(live.Text);
            Assert.True(button.IsLive);
            Assert.Equal(0.7, button.Opacity);
            Assert.Equal(17, button.Style.FontSize);
            Assert.Contains(FakeRecording.Phrase.Text, button.ScrollingText);
            fake.Publish(FakeRecording.Phrase with { Text = "Ещё фраза" });
            await Dispatcher.Yield(DispatcherPriority.Background);
            button.Finish();
            Assert.Contains("Ещё фраза", button.ScrollingText);
            router.SetDestination(false, TextDestination.Overlay);
            Assert.Null(session.Result);
            client.Response = Task.FromResult("Пояснение");
            await session.CaptureAsync(false);
            Assert.False(button.IsAutoStartPending);
            Assert.Contains("Пояснение", answer.Text);
            Assert.True(button.IsLive);
            Assert.Equal(1, answer.Opacity);
            router.SetDestination(false, TextDestination.Taskbar);
            Assert.Null(answer.Text);
            Assert.False(button.IsLive);
            Assert.Equal(1, button.Opacity);
            Assert.Contains("Пояснение", button.ScrollingText);
            button.Finish();
            Assert.True(button.IsLive);
            Assert.Contains("Ещё фраза", button.ScrollingText);
            router.SetDestination(true, TextDestination.Hidden);
            Assert.False(button.IsLive);
            Assert.Equal(0, fake.Stops);
            session.ToggleStealth();
            Assert.Null(button.ScrollingText);
            Assert.Null(live.Text);
            Assert.Null(answer.Text);
        }
        finally { line.Dismiss(); await recording.FinishAsync(); }
    });

    [Fact]
    public Task StreamedAnswerIsAnnouncedButOnlyTheFinishedOneEntersHistory() => UiThread.Run(async () =>
    {
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        settings.Current.ActiveProfile.AutoSendScreenshots = true;
        var recording = new RecordingSession(new FakeRecording().Start, settings: settings,
            listSources: () => [FakeRecording.Source]);
        using var router = new OutputRouter(session, recording, settings);
        router.SetDestination(false, TextDestination.Window);
        var streamed = new List<string?>();
        router.StreamChanged += streamed.Add;
        var release = new TaskCompletionSource<string>();
        client.Stream = async (stream, token) =>
        {
            stream!.Append("Часть ответа");
            return await release.Task.WaitAsync(token);
        };

        var capture = session.CaptureAsync(false);
        // The key loads asynchronously, so the first part may take more than one dispatcher turn.
        await Until(() => streamed.Count > 0);

        Assert.Equal(["Часть ответа"], streamed);
        Assert.Equal(TextDestination.Window, router.StreamTarget);
        Assert.Equal(0, router.AnswerCount);
        router.SetHidden(true);
        Assert.Equal(TextDestination.Hidden, router.StreamTarget);
        router.SetHidden(false);
        release.SetResult("Часть ответа и конец");
        await capture;

        Assert.Null(streamed[^1]);
        Assert.Equal(1, router.AnswerCount);
        Assert.Equal("Часть ответа и конец", router.Selected!.Text);
    });

    [Theory]
    [InlineData(TextDestination.Overlay)]
    [InlineData(TextDestination.Taskbar)]
    public Task CompactOutputsStartWithTheFirstPartAndContinueIntoTheFinishedAnswer(TextDestination target) =>
        UiThread.Run(async () =>
    {
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        settings.Current.ActiveProfile.AutoSendScreenshots = true;
        var recording = new RecordingSession(new FakeRecording().Start, settings: settings,
            listSources: () => [FakeRecording.Source]);
        using var button = new StatusButton(session, settings, TimeSpan.FromMinutes(1));
        using var router = new OutputRouter(session, recording, settings);
        router.SetDestination(false, target);
        var answer = new Line();
        var line = new StealthAnswerLine(answer, settings, scrollStep: TimeSpan.FromMinutes(1));
        using var display = new ProfileDisplay(router, recording, settings, button, line, new Line());
        var release = new TaskCompletionSource<string>();
        client.Stream = async (stream, token) =>
        {
            stream!.Append("Первая часть");
            return await release.Task.WaitAsync(token);
        };
        try
        {
            var capture = session.CaptureAsync(false);
            await Until(() => (target == TextDestination.Overlay ? answer.Text : button.ScrollingText) is not null);

            var shown = target == TextDestination.Overlay ? answer.Text : button.ScrollingText;
            Assert.Equal("ИИ по снимку · Первая часть", shown);
            Assert.True(target == TextDestination.Overlay ? line.IsGrowing : button.IsGrowing);
            Assert.Equal(0, router.AnswerCount);

            release.SetResult("Первая часть и конец.");
            await capture;

            Assert.Equal(1, router.AnswerCount);
            if (target == TextDestination.Overlay)
            {
                Assert.False(line.IsGrowing);
                Assert.True(line.IsPinned);
                Assert.Equal("ИИ по снимку · Первая часть и конец.", answer.Text);
            }
            else
            {
                Assert.False(button.IsAutoStartPending);
                Assert.True(button.KeepsPosition);
                Assert.Equal("ИИ по снимку · Первая часть и конец.", button.ScrollingText);
            }
        }
        finally { line.Dismiss(); }
    });
}
