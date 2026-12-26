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
    [InlineData(TextDestination.Overlay)]
    public Task SharedDestinationCanReturnToLiveAndPreviousAnswer(TextDestination target) => UiThread.Run(async () =>
    {
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        settings.Current.ActiveProfile.AutoSendScreenshots = true;
        settings.Current.ActiveProfile.ShowAnswers = AnswerVisibility.Streaming;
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
    [InlineData(TextDestination.Overlay, TextDestination.CursorCard)]
    public Task HidingStopsPendingAndActiveTextButRetainsNewSpeechAndAnswers(
        TextDestination liveTarget, TextDestination answerTarget) => UiThread.Run(async () =>
    {
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        settings.Current.ActiveProfile.AutoSendScreenshots = true;
        settings.Current.ActiveProfile.ShowAnswers = AnswerVisibility.Streaming;
        var fake = new FakeRecording();
        var recording = new RecordingSession(fake.Start, settings: settings, listSources: () => [FakeRecording.Source]);
        recording.Configure(FakeRecording.Source, "ru");
        using var router = new OutputRouter(session, recording, settings);
        router.SetDestination(true, liveTarget);
        router.SetDestination(false, answerTarget);
        var live = new Line();
        var answer = new Line();
        var line = new StealthAnswerLine(answer, settings);
        using var display = new ProfileDisplay(router, recording, settings, line, live);
        try
        {
            await recording.ToggleAsync();
            fake.Publish!(FakeRecording.Phrase);
            await Dispatcher.Yield(DispatcherPriority.Background);
            await session.CaptureAsync(false);
            Assert.NotNull(answer.Text);
            router.SetHidden(true);
            Assert.Null(live.Text);
            Assert.Null(answer.Text);
            client.Response = Task.FromResult("Поздний ответ");
            await session.CaptureAsync(false);
            fake.Publish(FakeRecording.Phrase with { Text = "Новая фраза" });
            await Dispatcher.Yield(DispatcherPriority.Background);
            router.ShowAnswer();
            Assert.Null(live.Text);
            Assert.Null(answer.Text);
            Assert.Equal(TextDestination.Hidden, router.Answer);
            Assert.Equal(TextDestination.Hidden, router.Live);
            Assert.Contains("Новая фраза", recording.CurrentTranscript);
            Assert.Equal(0, fake.Stops);
            var result = session.Result;
            router.SetHidden(false);
            Assert.Equal(liveTarget, router.Live);
            Assert.Equal(TextDestination.Hidden, router.Answer);
            router.ShowAnswer();
            Assert.Equal(answerTarget, router.Answer);
            Assert.Equal("Поздний ответ", router.Selected?.Text);
            Assert.Same(result, session.Result);
            Assert.Contains("Поздний ответ", answer.Text);
        }
        finally { line.Dismiss(); await recording.FinishAsync(); }
    });

    [Fact]
    public Task LiveOverlayAndCardSwitchWithoutSendingAndKeepIndependentStyle() => UiThread.Run(async () =>
    {
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        settings.Current.ActiveProfile.AutoSendScreenshots = true;
        settings.Current.ActiveProfile.ShowAnswers = AnswerVisibility.Streaming;
        var fake = new FakeRecording();
        var recording = new RecordingSession(fake.Start, settings: settings, listSources: () => [FakeRecording.Source]);
        recording.Configure(FakeRecording.Source, "ru");
        var liveStyle = settings.Current.ActiveProfile.TranscriptOutput;
        liveStyle.Destination = TextDestination.Overlay;
        liveStyle.TextOpacity = 4;
        liveStyle.FontSize = 17;
        liveStyle.Tint = TextTint.Mint;
        using var router = new OutputRouter(session, recording, settings);
        var live = new Line();
        var answer = new Line();
        var line = new StealthAnswerLine(answer, settings);
        using var display = new ProfileDisplay(router, recording, settings, line, live);
        try
        {
            await recording.ToggleAsync();
            fake.Publish!(FakeRecording.Phrase);
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.StartsWith("Речь · ", live.Text);
            Assert.Equal(0.4, live.Opacity);
            router.SetDestination(false, TextDestination.CursorCard);
            client.Response = Task.FromResult("Пояснение");
            await session.CaptureAsync(false);
            Assert.Contains("Пояснение", answer.Text);
            Assert.Equal(1, answer.Opacity);
            Assert.NotNull(live.Text);
            router.SetDestination(false, TextDestination.Overlay);
            Assert.Null(live.Text);
            Assert.NotNull(answer.Text);
            router.HideAnswer();
            Assert.NotNull(live.Text);
            Assert.Null(answer.Text);
            Assert.Equal(0, fake.Stops);
            session.ToggleStealth();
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
        settings.Current.ActiveProfile.ShowAnswers = AnswerVisibility.Streaming;
        var recording = new RecordingSession(new FakeRecording().Start, settings: settings,
            listSources: () => [FakeRecording.Source]);
        using var router = new OutputRouter(session, recording, settings);
        router.SetDestination(false, TextDestination.Window);
        var release = new TaskCompletionSource<string>();
        client.Stream = async (stream, token) =>
        {
            stream!.Append("Часть ответа");
            return await release.Task.WaitAsync(token);
        };

        var capture = session.CaptureAsync(false);
        // The key loads asynchronously, so the first part may take more than one dispatcher turn.
        await Until(() => router.Streaming);

        Assert.Equal("Часть ответа", router.VisibleAnswer?.Text);
        Assert.Equal(TextDestination.Window, router.Answer);
        Assert.Equal(0, router.AnswerCount);
        router.SetHidden(true);
        Assert.Equal(TextDestination.Hidden, router.Answer);
        router.SetHidden(false);
        release.SetResult("Часть ответа и конец");
        await capture;

        Assert.False(router.Streaming);
        Assert.Null(router.VisibleAnswer);
        Assert.Equal(1, router.AnswerCount);
        Assert.Equal("Часть ответа и конец", router.Selected!.Text);
    });

    [Theory]
    [InlineData(TextDestination.Overlay)]
    [InlineData(TextDestination.CursorCard)]
    public Task CompactOutputsStartWithTheFirstPartAndContinueIntoTheFinishedAnswer(TextDestination target) =>
        UiThread.Run(async () =>
    {
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        settings.Current.ActiveProfile.AutoSendScreenshots = true;
        settings.Current.ActiveProfile.ShowAnswers = AnswerVisibility.Streaming;
        var recording = new RecordingSession(new FakeRecording().Start, settings: settings,
            listSources: () => [FakeRecording.Source]);
        using var router = new OutputRouter(session, recording, settings);
        router.SetDestination(false, target);
        var answer = new Line();
        var line = new StealthAnswerLine(answer, settings, scrollStep: TimeSpan.FromMinutes(1));
        using var display = new ProfileDisplay(router, recording, settings, line, new Line());
        var release = new TaskCompletionSource<string>();
        client.Stream = async (stream, token) =>
        {
            stream!.Append("Первая часть");
            return await release.Task.WaitAsync(token);
        };
        try
        {
            var capture = session.CaptureAsync(false);
            await Until(() => (answer.Text) is not null);

            var shown = answer.Text;
            Assert.Equal("ИИ по снимку · Первая часть", shown);
            Assert.True(line.IsGrowing);
            Assert.Equal(0, router.AnswerCount);

            release.SetResult("Первая часть и конец.");
            await capture;

            Assert.Equal(1, router.AnswerCount);
            Assert.False(line.IsGrowing);
            Assert.True(line.IsPinned);
            Assert.Equal("ИИ по снимку · Первая часть и конец.", answer.Text);
        }
        finally { line.Dismiss(); }
    });

    [Theory]
    [InlineData(TextDestination.Overlay)]
    [InlineData(TextDestination.CursorCard)]
    public Task AnswerIsShownWithoutMarkupAndCopiedWithIt(TextDestination target) => UiThread.Run(async () =>
    {
        const string original = "**Ответ:** $\\frac{x^2}{2}$";
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        var profile = settings.Current.ActiveProfile;
        profile.AutoSendScreenshots = profile.CopyAnswers = true;
        profile.ShowAnswers = AnswerVisibility.Streaming;
        var recording = new RecordingSession(new FakeRecording().Start, settings: settings);
        using var router = new OutputRouter(session, recording, settings);
        router.SetDestination(false, target);
        var copies = new List<string>();
        router.CopyRequested += copies.Add;
        var answer = new Line();
        var line = new StealthAnswerLine(answer, settings, scrollStep: TimeSpan.FromMinutes(1));
        using var display = new ProfileDisplay(router, recording, settings, line, new Line());
        var release = new TaskCompletionSource<string>();
        client.Stream = async (stream, token) =>
        {
            stream!.Append(original[..^4]);
            return await release.Task.WaitAsync(token);
        };
        try
        {
            var capture = session.CaptureAsync(false);
            await Until(() => router.Streaming);
            Assert.Equal("ИИ по снимку · Ответ:", answer.Text);
            release.SetResult(original);
            await capture;
            Assert.Equal("ИИ по снимку · Ответ: x²/2", answer.Text);
            Assert.Equal([original], copies);
            Assert.Equal(original, router.Selected!.Text);
        }
        finally { line.Dismiss(); }
    });

    [Fact]
    public Task TickerShowsTheAnswerWithoutMarkup() => UiThread.Run(async () =>
    {
        var (session, _, client) = WindowRenderTests.CreateSession();
        client.Response = Task.FromResult("## Итог\n\n- **x** = $\\sqrt{2}$");
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        await session.SendAsync();
        using var ticker = new TickerPresenter(session);
        ticker.Open();
        Assert.Equal("Итог • x = √2", ticker.Window!.TickerText.Text);
    });

    [Fact]
    public Task ManualModeCopiesOnlyCompletedAnswersAndKeepsTheOpenAnswer() => UiThread.Run(async () =>
    {
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        var profile = settings.Current.ActiveProfile;
        profile.AutoSendScreenshots = true;
        var recording = new RecordingSession(new FakeRecording().Start, settings: settings);
        using var router = new OutputRouter(session, recording, settings);
        var copies = new List<string>();
        router.CopyRequested += copies.Add;
        client.Response = Task.FromResult("Первый");
        await session.CaptureAsync(false);
        Assert.Empty(copies);
        Assert.Null(router.VisibleAnswer);
        profile.CopyAnswers = true;
        router.ShowAnswer();
        var original = router.VisibleAnswer;
        Assert.Equal("Первый", original?.Text);
        var release = new TaskCompletionSource<string>();
        client.Stream = async (stream, token) =>
        {
            stream!.Append("Втор");
            return await release.Task.WaitAsync(token);
        };
        var task = session.CaptureAsync(false);
        await Until(() => session.StreamingAnswer != null);
        Assert.Empty(copies);
        Assert.Same(original, router.VisibleAnswer);
        release.SetResult("Второй");
        await task;
        Assert.Same(original, router.VisibleAnswer);
        Assert.Equal(["Второй"], copies);
        Assert.True(router.Step(1));
        Assert.Equal("Второй", router.VisibleAnswer?.Text);
        router.HideAnswer();
        client.Stream = (stream, _) =>
        {
            stream!.Append("Неполный");
            throw new System.IO.IOException("Сбой");
        };
        await session.CaptureAsync(false);
        Assert.True(session.Result?.IsPartial);
        Assert.Null(router.VisibleAnswer);
        client.Stream = null;
        router.SetHidden(true);
        await session.CaptureAsync(false);
        router.SetHidden(false);
        Assert.Null(router.VisibleAnswer);
        Assert.Equal(["Второй"], copies);
    });

    [Fact]
    public Task StreamingDoesNotReplaceReadingEvenAtHistoryLimit() => UiThread.Run(async () =>
    {
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        var profile = settings.Current.ActiveProfile;
        profile.AutoSendScreenshots = true;
        profile.ShowAnswers = AnswerVisibility.Streaming;
        var recording = new RecordingSession(new FakeRecording().Start, settings: settings);
        using var router = new OutputRouter(session, recording, settings);
        var view = new Line();
        var line = new StealthAnswerLine(view, settings, pinDuration: TimeSpan.FromMilliseconds(20));
        using var display = new ProfileDisplay(router, recording, settings, line, new Line());
        client.Response = Task.FromResult("Читаю");
        await session.CaptureAsync(false);
        var first = router.VisibleAnswer;
        var release = new TaskCompletionSource<string>();
        client.Stream = async (stream, token) =>
        {
            stream!.Append("Другой");
            return await release.Task.WaitAsync(token);
        };
        var task = session.CaptureAsync(false);
        await Until(() => session.StreamingAnswer != null);
        Assert.Contains("Читаю", view.Text);
        release.SetResult("Другой ответ");
        await task;
        client.Stream = null;
        client.Response = Task.FromResult("Повтор");
        for (var i = 0; i < OutputRouter.MaxAnswers; i++) await session.CaptureAsync(false);
        await Task.Delay(60);
        Assert.Equal(OutputRouter.MaxAnswers, router.AnswerCount);
        Assert.Same(first, router.VisibleAnswer);
        Assert.Contains("Читаю", view.Text);
        Assert.True(router.Step(1));
        Assert.True(router.Step(1));
        Assert.Equal(3, router.SelectedNumber);
        Assert.Contains("Повтор", view.Text);
    });

    [Fact]
    public Task ConsentIsCheckedWhenQueuedAndWhenCompleted() => UiThread.Run(async () =>
    {
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        var profile = settings.Current.ActiveProfile;
        profile.AutoSendScreenshots = true;
        var recording = new RecordingSession(new FakeRecording().Start, settings: settings);
        using var router = new OutputRouter(session, recording, settings);
        var copies = new List<string>();
        router.CopyRequested += copies.Add;
        var release = new TaskCompletionSource<string>();
        client.Response = release.Task;
        var first = session.CaptureAsync(false);
        await Until(() => session.IsSending);
        var second = session.CaptureAsync(false);
        await Until(() => session.HasWaiting);
        profile.CopyAnswers = true;
        release.SetResult("Без копирования");
        await Task.WhenAll(first, second);
        Assert.Empty(copies);
        client.Response = Task.FromResult("С копированием");
        await session.CaptureAsync(false);
        Assert.Equal(["С копированием"], copies);
    });

    [Fact]
    public Task TimeoutAppliesOnlyToAutomaticDisplay() => UiThread.Run(async () =>
    {
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        var profile = settings.Current.ActiveProfile;
        profile.AutoSendScreenshots = true;
        profile.ShowAnswers = AnswerVisibility.Timed;
        profile.AnswerSeconds = 1;
        var recording = new RecordingSession(new FakeRecording().Start, settings: settings);
        using var router = new OutputRouter(session, recording, settings);
        client.Response = Task.FromResult("Ответ");
        await session.CaptureAsync(false);
        Assert.True(router.IsAnswerShown);
        await Until(() => !router.IsAnswerShown);
        router.ShowAnswer();
        await Task.Delay(1100);
        Assert.True(router.IsAnswerShown);
        router.HideAnswer();
        settings.Current.EnableCaptureProtection = false;
        await session.CaptureAsync(false);
        router.ShowAnswer();
        Assert.False(router.IsAnswerShown);
    });

    [Theory]
    [InlineData(-2560, 0, 2560, 1440, 1.5)]
    [InlineData(0, -900, 1440, 900, 1.0)]
    [InlineData(1440, 0, 3840, 2160, 2.0)]
    public void CardStaysInsideEachMonitor(int x, int y, int width, int height, double scale)
    {
        var area = new PixelRect(x, y, width, height);
        foreach (var px in new[] { x, area.Right - 1 })
        foreach (var py in new[] { y, area.Bottom - 1 })
        {
            var frame = CursorPlacement.Fit(area, (px, py), scale, 316, 88, 28, 36);
            Assert.Equal((int)(316 * scale), frame.Width);
            Assert.Equal(frame, CaptureGeometry.Intersect(frame, area));
        }
    }
}
