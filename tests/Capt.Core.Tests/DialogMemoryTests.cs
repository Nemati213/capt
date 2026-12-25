using System.Text.Json;
using Capt.Core;

namespace Capt.Core.Tests;

public sealed class DialogMemoryTests
{
    private static readonly TranscriptTarget Speech = new(ApiProvider.Gemini, "speech", "Сделай конспект");

    private static Harness Rig(int turns = 3)
    {
        var rig = new Harness();
        rig.GeminiKeys.Save("gemini-key");
        rig.Settings.Current.ActiveProfile.MemoryTurns = turns;
        return rig;
    }

    private static Task Ask(CaptureSession session, string question) => session.AskAsync(question, Speech, () => { });

    private static string[] Sent(FakeClient client) =>
        client.Options[^1]!.History.SelectMany(turn => new[] { turn.Question, turn.Answer }).ToArray();

    [Fact]
    public async Task OffByDefaultAndEveryRequestStaysOnItsOwn()
    {
        var rig = new Harness();
        var session = rig.Create();
        await Ask(session, "один");
        await Ask(session, "два");
        Assert.Empty(Sent(rig.Client));
        Assert.False(session.HasMemory);
        Assert.Null(session.MemoryLabel);
        Assert.Equal(session.BufferLabel, session.ContextLabel);
        Assert.False(CaptAction.ForgetDialog.IsEnabled(session));
        Assert.Contains("выключена", CaptAction.ForgetDialog.UnavailableReason(session));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NextQuestionTakesTheLastTurnsAndTheLabelCountsThem(bool stealth)
    {
        var rig = Rig();
        rig.Settings.Current.StealthMode = stealth;
        var number = 0;
        rig.Client.Respond = () => $"ответ {++number}";
        var session = rig.Create();
        var raised = new List<string?>();
        session.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        foreach (var question in new[] { "вопрос 1", "вопрос 2", "вопрос 3", "вопрос 4" }) await Ask(session, question);
        Assert.Equal(["вопрос 1", "ответ 1", "вопрос 2", "ответ 2", "вопрос 3", "ответ 3"], Sent(rig.Client));
        Assert.Equal("Память: 6 сообщений", session.MemoryLabel);
        Assert.EndsWith("Память: 6 сообщений", session.ContextLabel);
        Assert.DoesNotContain("Память", session.BufferLabel);
        Assert.Contains(nameof(CaptureSession.ContextLabel), raised);
        await Ask(session, "вопрос 5");
        Assert.Equal("вопрос 2", Sent(rig.Client)[0]);
        Assert.DoesNotContain("вопрос", JsonSerializer.Serialize(rig.Settings.Current));
        // A follow-up keeps its own context and joins the dialog.
        await session.FollowUpAsync(1);
        Assert.Empty(Sent(rig.Client));
        await Ask(session, "вопрос 6");
        Assert.Equal(["вопрос 4", "ответ 4", "вопрос 5", "ответ 5", session.QuickFollowUp(1)!.Text, "ответ 6"], Sent(rig.Client));
    }

    [Fact]
    public async Task ScreenshotsAreMentionedButNeverSentAgain()
    {
        var rig = Rig();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        session.Prompt = "Что здесь?";
        await session.CaptureAsync(false);
        await session.SendAsync();
        await session.CaptureAsync(false);
        await Ask(session, "А здесь?");
        Assert.Equal(["Что здесь?\n[К вопросу прилагались снимки: 1. Сейчас их нет.]", "ответ"], Sent(rig.Client));
        Assert.Single(rig.Client.Batches[^1].Images);
    }

    [Fact]
    public async Task ProvidersNeverShareTheDialog()
    {
        var rig = Rig();
        var session = rig.Create();
        await Ask(session, "обычный");
        var entry = RecordingEntry.FromCapt(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "2026-12-25_10-00-00_000_1.wav"));
        Task Recent(string speech, string? question) => session.SendRecentAsync(Speech, entry,
            Task.FromResult(new SpeechFragment(speech)), question, () => { });
        await Recent("речь", null);
        Assert.Empty(Sent(rig.GeminiClient));
        await Recent("дальше", "О чём?");
        Assert.Equal(["речь", "ответ"], Sent(rig.GeminiClient));
        Assert.Equal("Память: OpenRouter 2, Gemini 4", session.MemoryLabel);
        await Ask(session, "ещё");
        Assert.Equal(["обычный", "ответ"], Sent(rig.Client));
        // Deleting a recording also removes what was said in it.
        session.RecordingRemoved(entry);
        Assert.Equal("Память: 4 сообщения", session.MemoryLabel);
        // The analysis of a saved recording stands alone and is not part of the dialog.
        await session.SendTranscriptAsync("запись из истории");
        Assert.Empty(Sent(rig.Client));
        Assert.Equal("Память: 4 сообщения", session.MemoryLabel);
    }

    [Fact]
    public async Task ForgettingCoversRunningWaitingAndFailedRequests()
    {
        var rig = Rig();
        var session = rig.Create();
        await Ask(session, "старый");
        rig.Client.Respond = () => throw new ProviderException("offline");
        await Ask(session, "неудачный");
        Assert.Equal(2, Sent(rig.Client).Length);
        rig.Client.Respond = () => "ok";
        await session.RetryAnalysisAsync();
        Assert.Equal(["старый", "ответ"], Sent(rig.Client));

        rig.Client.Respond = () => throw new ProviderException("offline");
        await Ask(session, "ещё неудачный");
        Assert.True(CaptAction.ForgetDialog.IsEnabled(session));
        session.ForgetDialog();
        Assert.Null(session.MemoryLabel);
        rig.Client.Respond = () => "ok";
        await session.RetryAnalysisAsync();
        Assert.Empty(Sent(rig.Client));

        var answer = new TaskCompletionSource<string>();
        rig.Client.RespondText = _ => answer.Task;
        var running = Ask(session, "выполняется");
        var waiting = Ask(session, "ждёт");
        session.ForgetDialog();
        answer.SetResult("поздно");
        await Task.WhenAll(running, waiting);
        Assert.Empty(Sent(rig.Client));
        Assert.False(session.HasMemory);
    }

    [Fact]
    public async Task WaitingQuestionSeesTheAnswerBeforeIt()
    {
        var rig = Rig();
        var answer = new TaskCompletionSource<string>();
        rig.Client.RespondText = _ => answer.Task;
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        var first = Ask(session, "один");
        var second = Ask(session, "два");
        answer.SetResult("первый ответ");
        await Task.WhenAll(first, second);
        Assert.Equal(["один", "первый ответ"], Sent(rig.Client));
    }

    [Fact]
    public async Task ProfileProviderAndSwitchingOffEndTheDialog()
    {
        var rig = Rig();
        var session = rig.Create();
        await Ask(session, "один");
        rig.Settings.Current.ActiveProfile.MemoryTurns = 0;
        session.RefreshBufferProfile();
        Assert.False(session.HasMemory);
        rig.Settings.Current.ActiveProfile.MemoryTurns = 3;
        await Ask(session, "два");
        Assert.True(session.HasMemory);
        await session.SelectProviderAsync(ApiProvider.Gemini);
        Assert.False(session.HasMemory);
        await Ask(session, "три");
        Assert.True(session.HasMemory);
        var first = rig.Settings.Current.ActiveProfileId;
        rig.Settings.Current.AddProfile("second");
        session.RefreshBufferProfile();
        Assert.False(session.HasMemory);
        rig.Settings.Current.ActiveProfileId = first;
        session.RefreshBufferProfile();
        await Ask(session, "четыре");
        Assert.Empty(Sent(rig.GeminiClient));
    }

    [Fact]
    public async Task LongTurnsAreShortenedAndTheOldestOnesLeft()
    {
        var rig = Rig(10);
        rig.Client.Respond = () => new string('о', 9_000);
        var session = rig.Create();
        for (var i = 0; i < 4; i++) await Ask(session, i + new string('в', 5_000));
        var history = rig.Client.Options[^1]!.History;
        // Two shortened turns fit the total, a third one does not.
        Assert.Equal(["1", "2"], history.Select(turn => turn.Question[..1]));
        Assert.All(history, turn => Assert.EndsWith("[Дальше сокращено.]", turn.Question));
        Assert.All(history, turn => Assert.InRange(turn.Question.Length + turn.Answer.Length, 11_900, 12_000));
        Assert.Equal("Память: 4 сообщения", session.MemoryLabel);
    }

    [Fact]
    public async Task EarlierTurnsGoBetweenTheInstructionAndTheQuestion()
    {
        var handler = new ChatCompletionClientTests.StubHandler("""{"choices":[{"message":{"content":"ok"}}]}""");
        await new ChatCompletionClient(handler).AnalyzeTextAsync("новый", "система", "m", "k",
            options: new() { History = [new("старый", "ответ")] });
        using var payload = JsonDocument.Parse(handler.RequestBody!);
        var messages = payload.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(["system", "user", "assistant", "user"], messages.Select(m => m.GetProperty("role").GetString()));
        Assert.Equal("старый", messages[1].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("ответ", messages[2].GetProperty("content").GetString());
        Assert.Equal("новый", messages[3].GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public void SettingIsSavedAndNormalized()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var store = new JsonSettingsStore(path);
            Assert.Equal(0, store.Current.ActiveProfile.MemoryTurns);
            store.Update(s => s.ActiveProfile.MemoryTurns = 5);
            Assert.Equal(5, new JsonSettingsStore(path).Current.ActiveProfile.MemoryTurns);
            store.Update(s => s.ActiveProfile.MemoryTurns = 99);
            Assert.Equal(0, new JsonSettingsStore(path).Current.ActiveProfile.MemoryTurns);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public async Task QuickFollowUpsUseTheProfileListAndExplainAMissingOne()
    {
        var rig = new Harness();
        var session = rig.Create();
        Assert.Equal(["Короче", "Подробнее", "Другой вариант", "Переведи"], Enumerable.Range(1, 4).Select(n => session.QuickFollowUp(n)!.Name));
        Assert.False(CaptAction.FollowUp1.IsEnabled(session));
        Assert.Contains("Нет готового ответа", CaptAction.FollowUp1.UnavailableReason(session));
        await session.FollowUpAsync(1);
        Assert.Empty(rig.Client.TranscriptCalls);

        await Ask(session, "вопрос");
        session.SetFollowUps([new() { Name = "Мой", Text = "Мой текст" }]);
        Assert.True(CaptAction.FollowUp1.IsEnabled(session));
        Assert.False(CaptAction.FollowUp2.IsEnabled(session));
        Assert.Contains("номером 2", CaptAction.FollowUp2.UnavailableReason(session));
        await session.FollowUpAsync(1);
        await session.FollowUpAsync(2);
        Assert.Equal(2, rig.Client.TranscriptCalls.Count);
        Assert.Equal("Мой текст", rig.Client.Options[^1]!.FollowUp!.Instruction);
        Assert.Equal(("Ctrl+Alt+1", "Ctrl+Alt+4"),
            (new ShortcutMap().Label(CaptAction.FollowUp1), new ShortcutMap().Label(CaptAction.FollowUp4)));
        Assert.Equal("Уточнение 3 из списка профиля", CaptAction.FollowUp3.Title());
    }
}
