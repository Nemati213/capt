using System.Text.Json;
using Capt.Core;

namespace Capt.Core.Tests;

public sealed class TypedQuestionTests
{
    private static readonly TranscriptTarget Speech = new(ApiProvider.Gemini, "speech", "Сделай конспект");
    private static readonly string Gap = Environment.NewLine + Environment.NewLine;

    [Fact]
    public void ShortcutAppearsOnUpgradeUnlessTheUserTookIt()
    {
        Assert.Equal("Ctrl+Alt+/", new ShortcutMap().Label(CaptAction.TypeQuestion));
        Assert.Equal("Ctrl+Alt+/", JsonSerializer.Deserialize<ShortcutMap>("""{"Layout":7}""")!.Label(CaptAction.TypeQuestion));
        var taken = JsonSerializer.Deserialize<ShortcutMap>("""{"Layout":7,"Settings":"Ctrl+Alt+/"}""")!;
        Assert.Equal("Ctrl+Alt+/", taken.Label(CaptAction.Settings));
        Assert.Null(taken.Label(CaptAction.TypeQuestion));
        Assert.True(ShortcutCommand.For(CaptAction.TypeQuestion) is { InNormalMode: true, InStealthMode: true });
    }

    [Fact]
    public void DraftErasesWholeCharactersAndWords()
    {
        var draft = new QuestionDraft();
        draft.Erase();
        draft.EraseWord();
        Assert.True(draft.IsEmpty);
        draft.Add("да 👩‍💻");
        draft.Erase();
        Assert.Equal("да ", draft.Text);
        draft.Add("e\u0301");
        draft.Erase();
        Assert.Equal("да ", draft.Text);
        draft.NewLine();
        Assert.Equal("да \n", draft.Text);
        draft.Erase();
        draft.Add("ещё слово  ");
        draft.EraseWord();
        Assert.Equal("да ещё ", draft.Text);
        draft.EraseWord();
        draft.EraseWord();
        draft.EraseWord();
        Assert.Equal("", draft.Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QuestionGoesAloneWhenTheBufferIsEmpty(bool stealth)
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = stealth;
        var session = rig.Create();
        session.Prompt = "Вопрос из окна";
        var starting = 0;
        await session.AskAsync("  Что такое DWM?\nКоротко. ", Speech, () => starting++);
        Assert.Equal(1, starting);
        var call = Assert.Single(rig.Client.TranscriptCalls);
        Assert.Equal("Что такое DWM?\nКоротко.", call.Text);
        Assert.Equal(session.ActiveSystemPrompt?.Text, call.System);
        Assert.Empty(rig.Client.Calls);
        Assert.Empty(rig.GeminiClient.TranscriptCalls);
        Assert.IsType<AnalysisSource.Question>(session.Result!.Source);
        Assert.Equal("Вопрос из окна", session.Prompt);
        Assert.DoesNotContain("DWM", JsonSerializer.Serialize(rig.Settings.Current));
        Assert.True(session.CanFollowUp);
    }

    [Fact]
    public async Task QuestionTakesTheWholeBufferAndReplacesThePrompt()
    {
        var rig = new Harness();
        var session = rig.Create();
        session.Prompt = "Вопрос из окна";
        await session.CaptureAsync(false);
        session.AttachClipboardText("код");
        await session.AskAsync("Где ошибка?", Speech, () => { });
        var (images, prompt) = Assert.Single(rig.Client.Batches);
        Assert.Single(images);
        Assert.Equal("Где ошибка?" + Gap + "код", prompt);
        Assert.False(session.HasAttachments);
        Assert.Empty(rig.Client.TranscriptCalls);
    }

    [Fact]
    public async Task QuestionAboutSpeechKeepsItsProviderButNotTheSummaryInstruction()
    {
        var rig = new Harness();
        rig.GeminiKeys.Save("gemini-key");
        var session = rig.Create();
        session.BufferTranscript(new(Entry(), "речь", IsFinal: false));
        await session.AskAsync("О чём это?", Speech, () => { });
        var call = Assert.Single(rig.GeminiClient.TranscriptCalls);
        Assert.Equal("О чём это?" + Gap + "речь", call.Text);
        Assert.Equal("speech", call.Model);
        Assert.NotEqual(Speech.Instruction, call.System);
        Assert.Empty(rig.Client.TranscriptCalls);
    }

    [Fact]
    public async Task FailedQuestionIsRetriedAndCancelledOneReturnsOnlyAttachments()
    {
        var rig = new Harness();
        var session = rig.Create();
        rig.Client.Respond = () => throw new ProviderException("offline");
        await session.AskAsync("Почему?", Speech, () => { });
        Assert.Equal("Повторить вопрос · OpenRouter", session.RetryLabel);
        Assert.DoesNotContain("Почему", session.RetryLabel + session.ErrorMessage + session.QueueNotice);
        rig.Client.Respond = () => "потому";
        await session.RetryAnalysisAsync();
        Assert.Equal("потому", session.Answer);
        Assert.Equal(["Почему?", "Почему?"], rig.Client.TranscriptCalls.Select(c => c.Text));

        var answer = new TaskCompletionSource<string>();
        rig.Client.RespondText = _ => answer.Task;
        var first = session.AskAsync("первый", Speech, () => { });
        session.AttachClipboardText("вложение");
        var second = session.AskAsync("второй", Speech, () => { });
        Assert.False(session.HasAttachments);
        session.CancelWaiting();
        Assert.Equal("вложение", Assert.Single(session.Buffer.Texts).Text);
        answer.SetResult("ответ");
        await Task.WhenAll(first, second);
        Assert.Equal(3, rig.Client.TranscriptCalls.Count);
    }

    private static RecordingEntry Entry() => RecordingEntry.FromCapt(
        Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "2026-12-25_10-00-00_000_1.wav"));

    [Fact]
    public async Task LastMinutesWaitForTheirPhraseAndNeverEnterTheBuffer()
    {
        var rig = new Harness();
        rig.GeminiKeys.Save("gemini-key");
        var session = rig.Create();
        session.Prompt = "Вопрос из окна";
        await session.CaptureAsync(false);
        var phrase = new TaskCompletionSource<SpeechFragment>();
        var request = session.SendRecentAsync(Speech, Entry(), phrase.Task, "Что ответить?", () => { });
        Assert.False(session.HasAttachments);
        Assert.Contains("последнюю фразу", session.AnalysisProgress);
        rig.GeminiClient.Respond = () => throw new ProviderException("offline");
        phrase.SetResult(new("последняя фраза", new(10, 130)));
        await request;
        var (images, prompt) = Assert.Single(rig.GeminiClient.Batches);
        Assert.Single(images);
        Assert.Equal("Что ответить?" + Gap + "последняя фраза", prompt);
        // Dropping the retry returns the screenshot. The speech is still in the recording.
        rig.GeminiClient.Respond = () => "ok";
        session.AttachClipboardText("новое");
        await session.AskAsync("Другое", Speech, () => { });
        Assert.Single(session.Buffer.Screenshots);
        Assert.Empty(session.Buffer.Transcripts);
    }

    [Fact]
    public async Task LastMinutesWithoutAQuestionUseTheSpeechInstructionAndSkipSilence()
    {
        var rig = new Harness();
        rig.GeminiKeys.Save("gemini-key");
        var session = rig.Create();
        var phrase = new TaskCompletionSource<SpeechFragment>();
        var request = session.SendRecentAsync(Speech, Entry(), phrase.Task, null, () => { });
        Assert.True(session.IsSendingRecent);
        session.AttachClipboardText("ещё");
        Assert.False(session.IsSendingRecent);
        Assert.True(session.DiscardLast());
        phrase.SetResult(new("речь", new(0, 30)));
        await request;
        Assert.False(session.IsSendingRecent);
        Assert.Equal(("речь", Speech.Instruction), rig.GeminiClient.TranscriptCalls.Select(c => (c.Text, c.System)).Single());

        await session.SendRecentAsync(Speech, Entry(), Task.FromResult(new SpeechFragment(" ")), null, () => { });
        Assert.Single(rig.GeminiClient.TranscriptCalls);
        Assert.Contains("нет речи", session.QueueNotice);
        // A typed question is not lost when nobody spoke. It goes to the provider of ordinary questions.
        await session.SendRecentAsync(Speech, Entry(), Task.FromResult(new SpeechFragment("")), "Кто это?", () => { });
        Assert.Equal("Кто это?", Assert.Single(rig.Client.TranscriptCalls).Text);
        Assert.IsType<AnalysisSource.Question>(session.Result!.Source);
    }

    [Fact]
    public void LengthOfTheLastMinutesIsNormalized()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var store = new JsonSettingsStore(path);
            Assert.Equal(120, store.Current.ActiveProfile.RecentSeconds);
            store.Update(s => s.ActiveProfile.RecentSeconds = 300);
            Assert.Equal(300, new JsonSettingsStore(path).Current.ActiveProfile.RecentSeconds);
            store.Update(s => s.ActiveProfile.RecentSeconds = 7);
            Assert.Equal(120, new JsonSettingsStore(path).Current.ActiveProfile.RecentSeconds);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public async Task FullQueueAndEmptyQuestionSendNothing()
    {
        var rig = new Harness();
        rig.Client.RespondText = async token => { await Task.Delay(Timeout.Infinite, token); return ""; };
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        Assert.True(session.AskAsync(" \n ", Speech, () => { }).IsCompleted);
        Assert.True(session.IsIdle);
        for (var i = 0; i <= CaptureSession.MaxWaiting; i++) _ = session.AskAsync($"вопрос {i}", Speech, () => { });
        Assert.False(CaptAction.TypeQuestion.IsEnabled(session));
        Assert.Contains("Очередь", CaptAction.TypeQuestion.UnavailableReason(session));
        session.AttachClipboardText("остаётся");
        Assert.True(session.AskAsync("лишний", Speech, () => { }).IsCompleted);
        Assert.Equal("остаётся", Assert.Single(session.Buffer.Texts).Text);
        session.StopAnalysis();
    }
}
