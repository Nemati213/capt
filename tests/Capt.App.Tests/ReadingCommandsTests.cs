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
        Assert.Equal(TextDestination.Overlay, router.Answer);
        router.ShowAnswer(switchAnswer: true);
        Assert.Equal("Ответ 11", router.Selected!.Text);
        router.ShowAnswer(switchAnswer: true);
        Assert.Equal("Ответ 10", router.Selected!.Text);
        Assert.Same(result, session.Result);

        // Changing a preference cannot reveal private text.
        router.HideAnswer();
        router.SetDestination(false, TextDestination.Window);
        Assert.Equal(TextDestination.Hidden, router.Answer);
        router.ShowAnswer();
        Assert.Equal(TextDestination.Window, router.Answer);
        Assert.Equal(RecordingPhase.Idle, recording.Phase);

        client.Response = Task.FromResult("Новый ответ");
        router.HideAnswer();
        await session.CaptureAsync(false);
        Assert.False(router.IsAnswerShown);
        Assert.Equal(router.AnswerCount, router.SelectedNumber);
        session.ToggleStealth();
        Assert.Equal(0, router.AnswerCount);
        Assert.False(router.Step(-1));
    });

    [Fact]
    public Task ClipboardPayloadContainsOnlyAnswerAndPrivacyFlags() => UiThread.Run(() =>
    {
        var data = AppController.ClipboardData("Тестовый ответ", protect: true);
        Assert.Equal("Тестовый ответ", data.GetData(System.Windows.DataFormats.UnicodeText));
        foreach (var flag in new[] { "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
        {
            var stream = Assert.IsType<System.IO.MemoryStream>(data.GetData(flag));
            Assert.Equal(BitConverter.GetBytes(0), stream.ToArray());
        }
        return Task.CompletedTask;
    });

    [Fact]
    public Task FeedbackFollowsTheChosenModeAndNeverShowsWhileHidden() => UiThread.Run(async () =>
    {
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        settings.Current.ActiveProfile.AutoSendScreenshots = true;
        client.Response = Task.FromResult("Ответ");
        await session.CaptureAsync(false);
        var privacy = new WindowPrivacy((_, _) => null);
        using var feedback = new CommandFeedbackPresenter(settings, privacy);
        foreach (var mode in Enum.GetValues<CommandFeedback>())
        {
            settings.Current.CommandFeedback = mode;
            feedback.Report("Ответ скрыт");
            feedback.Report("Ошибка", error: true);
            Assert.Null(feedback.LastShown);
        }
        session.ToggleStealth();
        privacy.Hide();
        settings.Current.CommandFeedback = CommandFeedback.Notification;
        feedback.Report("Запрос отменён");
        Assert.Null(feedback.LastShown);
    });
}
