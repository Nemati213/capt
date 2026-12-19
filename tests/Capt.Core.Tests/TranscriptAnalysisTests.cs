using System.Text.Json;
using Capt.Core;

namespace Capt.Core.Tests;

public class TranscriptAnalysisTests
{
    private const int Limit = TranscriptAnalysis.PartSize;
    private static readonly string First = "[00:01] " + new string('я', 9000) + "\r\n";
    private static readonly string Second = "[00:22] " + new string('b', 8000);

    private static RecordingEntry TestRecording() => RecordingEntry.FromCapt(Path.Combine(Path.GetTempPath(),
        Guid.NewGuid().ToString(), "2026-12-16_12-00-00_001_123.wav"));

    [Fact]
    public async Task MissingProfileKeyNeverUsesTheScreenshotProviderOrChangesItsDraft()
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = true;
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        session.DraftApiKey = "unsaved";
        var target = new TranscriptTarget(ApiProvider.Gemini, "text-only", "Задача");
        await session.SendProfileTranscriptAsync("   ", TestRecording(), target);
        Assert.Equal(0, rig.GeminiKeys.Loads);
        await session.SendProfileTranscriptAsync("Фраза", TestRecording(), target);
        Assert.Equal(StealthStatus.Failed, session.StealthStatus);
        Assert.Contains("Gemini", session.ErrorMessage);
        Assert.Equal("unsaved", session.DraftApiKey);
        Assert.Equal("sk-test", session.ApiKey);
        Assert.Equal(ApiProvider.OpenRouter, session.Provider);
        Assert.Empty(rig.Client.TranscriptCalls);
        Assert.Empty(rig.GeminiClient.TranscriptCalls);
    }

    [Fact]
    public async Task ProfileRetryKeepsOriginalProviderAndSnapshotEvenWhenManualSettingsDiffer()
    {
        var rig = new Harness();
        var session = rig.Create();
        rig.GeminiKeys.Save("gemini-key");
        var target = new TranscriptTarget(ApiProvider.Gemini, "lecture-model", "Моя инструкция");
        rig.GeminiClient.Respond = () => throw new ProviderException("ошибка");
        await session.SendProfileTranscriptAsync("Фраза", TestRecording(), target);
        Assert.True(session.CanRetryAnalysis);
        rig.GeminiClient.Respond = () => "готово";
        await session.RetryAnalysisAsync();
        Assert.Equal(2, rig.GeminiClient.TranscriptCalls.Count);
        Assert.All(rig.GeminiClient.TranscriptCalls, c =>
            Assert.Equal(("Фраза", "Моя инструкция", "lecture-model", "gemini-key"), c));
        Assert.Empty(rig.Client.TranscriptCalls);
        Assert.Equal("готово", session.Answer);
        Assert.NotNull(session.SummaryError);
        Assert.False(session.CanRetryAnalysis);
    }

    [Theory]
    [InlineData(ApiProvider.Gemini, "generativelanguage.googleapis.com")]
    [InlineData(ApiProvider.OpenRouter, "openrouter.ai")]
    public async Task CancellingHttpMidLectureResumesWithoutLosingOrRepeatingLines(ApiProvider provider, string host)
    {
        using var http = new LectureHandler();
        ProviderConnection Connection(ApiProvider p) => new(new FakeKeyStore($"test-{p}"), new ChatCompletionClient(http, p));
        var session = new CaptureSession(new MemorySettingsStore(new AppSettings { Provider = provider, AllowTranscriptSplitting = true }),
            Connection(ApiProvider.OpenRouter), Connection(ApiProvider.Gemini), new FakeCapture(), new FakePicker());
        var transcript = string.Join("\r\n", Enumerable.Range(0, 1080).Select(i =>
            $"[{TimeSpan.FromSeconds(i * 5):hh\\:mm\\:ss}] Фраза {i}. Обсуждаем графы и паросочетания в двудольных графах."));
        var request = session.SendTranscriptAsync(transcript);
        await http.SecondPartStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.CancelAnalysis();
        await request.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(http.WasCancelled);
        Assert.Equal(2, http.Bodies.Count);
        Assert.True(session.CanRetryAnalysis);
        await session.RetryAnalysisAsync();
        Assert.Equal("конспект", session.Answer);
        Assert.Equal(http.Bodies[1], http.Bodies[2]);
        http.Bodies.RemoveAt(1); // The interrupted request is the only one repeated.
        Assert.Equal(transcript, string.Concat(http.Bodies.SkipLast(1)));
        Assert.All(http.Bodies, text => Assert.InRange(text.Length, 1, Limit));
        Assert.All(http.Endpoints, endpoint => Assert.Equal((host, $"test-{provider}"), endpoint));
        Assert.Equal(string.Join("\n\n", Enumerable.Repeat("конспект", http.Bodies.Count - 1)), http.Bodies.Last());
    }

    private sealed class LectureHandler : HttpMessageHandler
    {
        public readonly TaskCompletionSource SecondPartStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<string> Bodies = [];
        public readonly List<(string, string)> Endpoints = [];
        public bool WasCancelled { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Endpoints.Add((request.RequestUri!.Host, request.Headers.Authorization!.Parameter!));
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var content = json.RootElement.GetProperty("messages")[1].GetProperty("content");
            Bodies.Add(Assert.Single(content.EnumerateArray()).GetProperty("text").GetString()!);
            if (Bodies.Count == 2)
            {
                SecondPartStarted.SetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { WasCancelled = token.IsCancellationRequested; }
            }
            return new HttpResponseMessage
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"конспект"}}]}""")
            };
        }
    }

    [Fact]
    public void PrefersCompleteLinesAndPreservesUnicodeAndWordOrder()
    {
        Assert.Equal([First, Second], TranscriptAnalysis.Split(First + Second));
        var input = new string('x', Limit - 1) + "🎙️" + new string('ж', Limit) + " конец";
        var parts = TranscriptAnalysis.Split(input);
        Assert.Equal(input, string.Concat(parts));
        Assert.All(parts, p =>
        {
            Assert.InRange(p.Length, 1, Limit);
            Assert.False(char.IsHighSurrogate(p[^1]));
            Assert.False(char.IsLowSurrogate(p[0]));
        });
    }

    [Theory]
    [InlineData(ApiProvider.Gemini)]
    [InlineData(ApiProvider.OpenRouter)]
    public async Task ResumesAtFailedPartAndUsesOnlyNotesForFinalRequest(ApiProvider provider)
    {
        var rig = new Harness();
        rig.Settings.Current.AllowTranscriptSplitting = true;
        rig.Settings.Current.Provider = provider;
        rig.GeminiKeys.Save("gemini-key");
        var client = provider == ApiProvider.Gemini ? rig.GeminiClient : rig.Client;
        var session = rig.Create();
        session.Model = "lecture-model";
        session.SaveSystemPrompt(new SystemPrompt { Name = "Лекция", Text = "Разбери формулы" });
        var progress = new List<string>();
        session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(session.AnalysisProgress) && session.AnalysisProgress is { } stage)
                progress.Add(stage);
        };
        client.Respond = () => client.TranscriptCalls.Count switch
        {
            1 => "начало", 2 => throw new ProviderException("лимит"), 3 => "конец", _ => "итог"
        };
        await session.SendTranscriptAsync(First + Second);
        Assert.True(session.CanRetryAnalysis);
        Assert.Null(session.Answer);
        Assert.Contains("лимит", session.ResultText);
        await session.RetryAnalysisAsync();
        Assert.Equal("итог", session.Answer);
        Assert.False(session.CanRetryAnalysis);
        Assert.Null(session.AnalysisProgress);
        Assert.Equal([First, Second, Second, "начало\n\nконец"], client.TranscriptCalls.Select(c => c.Text));
        Assert.All(client.TranscriptCalls, c =>
        {
            Assert.Contains("Разбери формулы", c.System);
            Assert.Equal("lecture-model", c.Model);
            Assert.Equal(provider == ApiProvider.Gemini ? "gemini-key" : "sk-test", c.Key);
        });
        Assert.Contains("Часть 2 из 2…", progress);
        Assert.Contains("Собираю итоговый ответ…", progress);
        Assert.Empty(rig.Capture.Regions);
    }

    [Fact]
    public async Task CancelStopsFurtherCallsAndAllowsExplicitRetry()
    {
        var rig = new Harness();
        rig.Settings.Current.AllowTranscriptSplitting = true;
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        rig.Client.RespondText = async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return "не должно появиться";
        };
        var running = session.SendTranscriptAsync(First + Second);
        Assert.True(session.CanCancelAnalysis);
        var waiting = session.SendTranscriptAsync("другой текст");
        Assert.Equal(1, session.WaitingCount);
        session.CancelWaiting();
        await waiting.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(session.CanCancelAnalysis);
        session.CancelAnalysis();
        await running.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Single(rig.Client.TranscriptCalls);
        Assert.Equal("Запрос отменён", session.ResultStatus);
        Assert.Null(session.ErrorMessage);
        Assert.True(session.IsIdle);
        Assert.True(session.CanRetryAnalysis);
        rig.Client.RespondText = null;
        await session.RetryAnalysisAsync();
        Assert.Equal(4, rig.Client.TranscriptCalls.Count);
        Assert.Equal("ответ", session.ResultText);
    }

    [Fact]
    public async Task LateResponseAfterCancelIsDiscardedAndNextSendUsesFreshTranscript()
    {
        var rig = new Harness();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        var pending = new TaskCompletionSource<string>();
        rig.Client.RespondText = _ => pending.Task;
        var running = session.SendTranscriptAsync("в процессе");
        session.CancelAnalysis();
        pending.SetResult("устаревший ответ");
        await running;
        Assert.Null(session.Answer);
        rig.Client.RespondText = null;
        await session.SendTranscriptAsync("чистовой текст");
        await session.RetryAnalysisAsync();
        Assert.Equal(["в процессе", "чистовой текст"], rig.Client.TranscriptCalls.Select(c => c.Text));
    }

    [Fact]
    public async Task TemplateChangeDiscardsTheOldRetryAndAppliesToAllParts()
    {
        var rig = new Harness();
        rig.Settings.Current.AllowTranscriptSplitting = true;
        var session = rig.Create();
        session.SelectedTemplate = session.TranscriptTemplates.Single(t => t.Id == "meeting");
        rig.Client.Respond = () => throw new ProviderException("ошибка");
        await session.SendTranscriptAsync(First + Second);
        Assert.True(session.CanRetryAnalysis);
        session.SelectedTemplate = session.TranscriptTemplates.Single(t => t.Id == "lecture");
        Assert.False(session.CanRetryAnalysis);
        rig.Client.Respond = () => "готово";
        await session.SendTranscriptAsync(First + Second);
        Assert.Equal(4, rig.Client.TranscriptCalls.Count);
        Assert.All(rig.Client.TranscriptCalls.Skip(1), c => Assert.Contains("формулы и основные шаги", c.System));
    }

    [Fact]
    public async Task ProviderChangeDiscardsTheOldTranscript()
    {
        var rig = new Harness();
        var session = rig.Create();
        rig.Client.Respond = () => throw new ProviderException("ошибка");
        await session.SendTranscriptAsync(First);
        Assert.True(session.CanRetryAnalysis);
        await session.SelectProviderAsync(ApiProvider.Gemini);
        Assert.False(session.CanRetryAnalysis);
        await session.RetryAnalysisAsync();
        Assert.Empty(rig.GeminiClient.TranscriptCalls);
    }

    [Fact]
    public async Task MultipleRoundsStayBoundedAndFinalRetrySkipsAllCompletedCalls()
    {
        var rig = new Harness();
        rig.Settings.Current.AllowTranscriptSplitting = true;
        var session = rig.Create();
        // Five parts -> two groups -> one final request.
        rig.Client.Respond = () => rig.Client.TranscriptCalls.Count switch
        {
            <= 5 => new string('x', 3900), 6 => "A", 7 => "B",
            8 => throw new ProviderException("ошибка сети"), _ => "готово"
        };
        await session.SendTranscriptAsync(new string('а', 5 * Limit));
        Assert.True(session.CanRetryAnalysis);
        await session.RetryAnalysisAsync();
        Assert.Equal("готово", session.ResultText);
        Assert.Equal(9, rig.Client.TranscriptCalls.Count);
        Assert.All(rig.Client.TranscriptCalls, c => Assert.InRange(c.Text.Length, 1, Limit));
        Assert.Equal("A\n\nB", rig.Client.TranscriptCalls[^1].Text);
        Assert.Equal(rig.Client.TranscriptCalls[^2], rig.Client.TranscriptCalls[^1]);
    }
}
