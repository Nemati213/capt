using Capt.App.Audio;
using Capt.App.Platform;
using Capt.App.UI;
using Capt.Core;

namespace Capt.App.Tests;

/// <summary>Stage 10.5–10.6: answer navigation and command feedback. Nothing is shown on screen or sent again.</summary>
public class ReadingCommandsTests
{
    [Fact]
    public Task AnswerHistoryStepsHidesAndShowsWithoutSendingAgain() => UiThread.Run(async () =>
    {
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        settings.Current.ActiveProfile.AutoSendScreenshots = true;
        var recording = new RecordingSession(new FakeRecording().Start, settings: settings,
                                             listSources: () => [FakeRecording.Source]);
        using var router = new OutputRouter(session, recording, settings);
        for (var i = 1; i <= OutputRouter.MaxAnswers + 2; i++)
        {
            client.Response = Task.FromResult($"Ответ {i}");
            await session.CaptureAsync(false);
        }
        var result = session.Result;
        Assert.Equal(OutputRouter.MaxAnswers, router.AnswerCount);
        Assert.Equal(OutputRouter.MaxAnswers, router.SelectedNumber);
        Assert.Equal("Ответ 11", router.Selected!.Text);
        Assert.False(router.Step(1));

        for (var i = 1; i < OutputRouter.MaxAnswers; i++) Assert.True(router.Step(-1));
        Assert.Equal("Ответ 3", router.Selected!.Text);
        Assert.False(router.Step(-1));
        Assert.True(router.OnPrevious);
        Assert.True(router.IsAnswerShown);

        router.HideAnswer();
        Assert.False(router.IsAnswerShown);
        Assert.Equal(TextDestination.Hidden, router.Answer);
        Assert.Equal("Ответ 3", router.Selected!.Text);
        Assert.True(router.Step(1));
        Assert.True(router.IsAnswerShown);
        Assert.Equal("Ответ 4", router.Selected!.Text);
        router.HideAnswer();
        router.ShowAnswer();
        Assert.Equal(TextDestination.Taskbar, router.Answer);
        router.ShowAnswer(switchAnswer: true);
        Assert.Equal("Ответ 11", router.Selected!.Text);
        router.ShowAnswer(switchAnswer: true);
        Assert.Equal("Ответ 10", router.Selected!.Text);
        Assert.Same(result, session.Result);

        // Choosing where the answer goes shows it again, without touching the recording.
        router.HideAnswer();
        router.SetDestination(false, TextDestination.Window);
        Assert.Equal(TextDestination.Window, router.Answer);
        Assert.Equal(RecordingPhase.Idle, recording.Phase);

        client.Response = Task.FromResult("Новый ответ");
        router.HideAnswer();
        await session.CaptureAsync(false);
        Assert.True(router.IsAnswerShown);
        Assert.Equal(router.AnswerCount, router.SelectedNumber);
        session.ToggleStealth();
        Assert.Equal(0, router.AnswerCount);
        Assert.False(router.Step(-1));
    });

    [Fact]
    public Task FeedbackFollowsTheChosenModeAndNeverShowsWhileHidden() => UiThread.Run(async () =>
    {
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        settings.Current.ActiveProfile.AutoSendScreenshots = true;
        client.Response = Task.FromResult("Ответ");
        await session.CaptureAsync(false);
        using var button = new StatusButton(session, settings, TimeSpan.FromMinutes(1));
        button.CancelAutoStart();
        var privacy = new WindowPrivacy((_, _) => null);
        using var feedback = new CommandFeedbackPresenter(settings, button, privacy);

        settings.Current.CommandFeedback = CommandFeedback.Off;
        feedback.Report("Ответ скопирован");
        feedback.Report("Ответа пока нет.", error: true);
        Assert.Null(feedback.LastShown);
        Assert.Null(button.ScrollingText);

        settings.Current.CommandFeedback = CommandFeedback.ErrorsOnly;
        settings.Current.ActiveProfile.AnswerOutput.Destination = TextDestination.Taskbar;
        feedback.Report("Ответ скопирован");
        Assert.Null(feedback.LastShown);

        settings.Current.CommandFeedback = CommandFeedback.Taskbar;
        feedback.Report("Буфер очищен");
        Assert.Equal("Буфер очищен", feedback.LastShown);
        Assert.True(button.IsNotice);
        Assert.Equal("Буфер очищен", button.ScrollingText);
        var passes = 0;
        var notices = 0;
        button.PassFinished += () => passes++;
        button.NoticeFinished += () => notices++;
        button.Finish();
        Assert.Equal((0, 1), (passes, notices));

        // The button reading the answer is never interrupted; a success then stays quiet.
        button.Toggle();
        Assert.False(button.IsNotice);
        feedback.Report("Профиль «Лекции»");
        Assert.Equal("Буфер очищен", feedback.LastShown);
        Assert.Contains("Ответ", button.ScrollingText);
        button.Toggle();

        privacy.Hide();
        feedback.Report("Запрос отменён");
        feedback.Report("Нет активного запроса к ИИ.", error: true);
        Assert.Equal("Буфер очищен", feedback.LastShown);
        Assert.Null(button.ScrollingText);
    });
}
