using System.Net;
using Capt.Core;

namespace Capt.Core.Tests;

public class ProviderWorkflowTests
{
    [Theory]
    [InlineData("brief", "тезисов")]
    [InlineData("lecture", "формулы")]
    [InlineData("meeting", "Ответственный")]
    public async Task TemplateIsRememberedAndIndependentOfScreenshotPrompt(string id, string expected)
    {
        var rig = new Harness();
        rig.Settings.Current.TranscriptTemplateId = "unknown";
        var session = rig.Create();
        Assert.Equal("default", session.SelectedTemplate.Id);
        session.SaveSystemPrompt(new SystemPrompt { Name = "Снимок", Text = "Подпиши картинку" });
        session.SelectedTemplate = session.TranscriptTemplates.Single(t => t.Id == id);
        var reopened = rig.Create();
        Assert.Equal(id, reopened.SelectedTemplate.Id);
        Assert.Equal("Подпиши картинку", reopened.ActiveSystemPrompt?.Text);
        await reopened.SendTranscriptAsync("Текст лекции");
        var call = Assert.Single(rig.Client.TranscriptCalls);
        Assert.Contains(expected, call.System);
        Assert.DoesNotContain("Подпиши картинку", call.System);
    }

    [Theory]
    [InlineData(ApiProvider.Gemini)]
    [InlineData(ApiProvider.OpenRouter)]
    public async Task SendsTranscriptToSelectedProvider(ApiProvider provider)
    {
        var rig = new Harness();
        rig.Settings.Current.Provider = provider;
        rig.GeminiKeys.Save("gemini-test");
        var client = provider == ApiProvider.Gemini ? rig.GeminiClient : rig.Client;
        var session = rig.Create();
        session.SaveSystemPrompt(new SystemPrompt { Name = "Лекция", Text = "Выдели тезисы" });
        session.Model = "chosen-model";
        await session.SendTranscriptAsync(" ");
        Assert.Empty(client.TranscriptCalls);
        Assert.Contains("нет распознанных фраз", session.ResultText);
        const string transcript = "[00:01] Первая фраза.\n[00:07] Вторая фраза.";
        await session.SendTranscriptAsync(transcript);
        var call = Assert.Single(client.TranscriptCalls);
        Assert.Equal(transcript, call.Text);
        Assert.Equal("Выдели тезисы", call.System);
        Assert.Equal("chosen-model", call.Model);
        Assert.Equal(provider == ApiProvider.Gemini ? rig.GeminiKeys.Key : rig.Keys.Key, call.Key);
        Assert.Empty(rig.Capture.Regions);
        Assert.Equal("ответ", session.ResultText);
        Assert.Null(session.ErrorMessage);
    }

    [Theory]
    [InlineData(ApiProvider.Gemini, 429, "квот")]
    [InlineData(ApiProvider.OpenRouter, 402, "баланс")]
    public async Task CancelFailureAndRetry(ApiProvider provider, int quotaStatus, string quotaMessage)
    {
        var transport = new TestTransport();
        var openRouter = new ProviderConnection(new FakeKeyStore("router-test"), new ChatCompletionClient(transport, ApiProvider.OpenRouter));
        var gemini = new ProviderConnection(new FakeKeyStore("gemini-test"), new ChatCompletionClient(transport, ApiProvider.Gemini));
        var capture = new FakeCapture();
        var picker = new FakePicker();
        var settings = new MemorySettingsStore(new AppSettings { Provider = provider });
        var session = new CaptureSession(settings, openRouter, gemini, capture, picker);
        await session.LoadApiKeyIfNeededAsync();
        Assert.True(await session.CaptureAsync(true));
        await session.SendAsync();
        Assert.Equal("Готово", session.ResultText);
        Assert.Equal(provider == ApiProvider.Gemini ? "gemini-test" : "router-test", transport.Token);
        Assert.Equal(provider == ApiProvider.Gemini ? "generativelanguage.googleapis.com" : "openrouter.ai", transport.Host);
        var screenshot = session.Screenshot;

        picker.Result = null;
        Assert.False(await session.CaptureAsync(true));
        Assert.Same(screenshot, session.Screenshot);
        Assert.Equal("Готово", session.ResultText);
        Assert.Equal(1, transport.Requests);

        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.Reply = () => { started.TrySetResult(); return pending.Task; };
        var sending = session.SendAsync();
        Assert.Empty(session.ResultText);
        Assert.False(session.CanSend);
        await session.SendAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, transport.Requests);
        pending.SetException(new HttpRequestException("Соединение прервано"));
        await sending;
        Assert.Contains(provider.ToString(), session.ResultText);
        Assert.Contains("Соединение прервано", session.ResultText);
        Assert.True(session.CanSend);

        transport.Reply = () => Task.FromResult(new HttpResponseMessage((HttpStatusCode)quotaStatus));
        await session.SendAsync();
        Assert.Equal("Ошибка", session.ResultStatus);
        Assert.Contains(quotaMessage, session.ResultText);
        Assert.Same(screenshot, session.Screenshot);

        transport.Reply = TestTransport.Success;
        await session.SendAsync();
        Assert.Equal("Готово", session.ResultText);
        Assert.Null(session.ErrorMessage);
        Assert.Equal(4, transport.Requests);

        capture.Error = CaptureException.DisplayUnavailable();
        await session.CaptureAsync(false);
        Assert.Null(session.Screenshot);
        Assert.Null(session.Answer);
        Assert.False(session.CanSend);
        await session.SendAsync();
        Assert.Equal(4, transport.Requests);
        capture.Error = null;
        await session.CaptureAsync(false);
        await session.SendAsync();
        Assert.Equal("Готово", session.ResultText);
    }

    [Theory]
    [InlineData(ApiProvider.Gemini)]
    [InlineData(ApiProvider.OpenRouter)]
    public async Task MultipleScreensAndTextUseOneUserMessage(ApiProvider provider)
    {
        var transport = new TestTransport();
        var client = new ChatCompletionClient(transport, provider);
        await client.AnalyzeImagesAsync([new([1], 1, 1), new([2], 1, 1)], "вопрос", "инструкция",
            AnalysisRequest.DefaultModel(provider), "key", CancellationToken.None);
        Assert.Equal(1, transport.Requests);
        using var json = System.Text.Json.JsonDocument.Parse(transport.Payload!);
        var messages = json.RootElement.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        var parts = messages[1].GetProperty("content");
        Assert.Equal(3, parts.GetArrayLength());
        Assert.Equal("вопрос", parts[0].GetProperty("text").GetString());
        Assert.EndsWith(",AQ==", parts[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.EndsWith(",Ag==", parts[2].GetProperty("image_url").GetProperty("url").GetString());
    }

    [Theory]
    [InlineData(ApiProvider.Gemini)]
    [InlineData(ApiProvider.OpenRouter)]
    public async Task ReadinessSendsOnlyDiagnosticContentAndSanitizesHttpErrors(ApiProvider provider)
    {
        var transport = new TestTransport();
        var settings = new MemorySettingsStore(new AppSettings { Provider = provider });
        var session = new CaptureSession(settings,
            new(new FakeKeyStore("router-test"), new ChatCompletionClient(transport, ApiProvider.OpenRouter)),
            new(new FakeKeyStore("gemini-test"), new ChatCompletionClient(transport, ApiProvider.Gemini)),
            new FakeCapture(), new FakePicker());
        session.SaveSystemPrompt(new SystemPrompt { Name = "Private", Text = "private instruction" });
        session.Prompt = "private question";
        await session.CaptureAsync(false);
        await session.CheckProviderAsync(null, default);
        Assert.Equal(0, transport.Requests);
        Assert.Contains("ответ за", await session.CheckProviderAsync([4, 5, 6], default));
        Assert.Equal(1, transport.Requests);
        Assert.Equal(provider == ApiProvider.Gemini ? "gemini-test" : "router-test", transport.Token);
        Assert.DoesNotContain("private", transport.Payload);
        using var json = System.Text.Json.JsonDocument.Parse(transport.Payload!);
        var root = json.RootElement;
        Assert.True(root.GetProperty("stream").GetBoolean());
        var parts = root.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(2, parts.GetArrayLength());
        Assert.EndsWith(",BAUG", parts[1].GetProperty("image_url").GetProperty("url").GetString());

        transport.Reply = () => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""{"error":{"message":"secret"}}""")
        });
        var report = await session.CheckProviderAsync([1], default);
        Assert.Contains("ключ отклонён", report);
        Assert.DoesNotContain("secret", report);
        Assert.Equal(2, transport.Requests);
    }

    [Theory]
    [InlineData(ApiProvider.Gemini, false)]
    [InlineData(ApiProvider.OpenRouter, false)]
    [InlineData(ApiProvider.Gemini, true)]
    [InlineData(ApiProvider.OpenRouter, true)]
    public async Task FollowUpUsesAssistantRoleAndReplaysOriginalUserMessage(ApiProvider provider, bool images)
    {
        var transport = new TestTransport();
        var settings = new MemorySettingsStore(new AppSettings { Provider = provider });
        var connection = new ProviderConnection(new FakeKeyStore("test-key"), new ChatCompletionClient(transport, provider));
        var session = new CaptureSession(settings, connection, connection, new FakeCapture(), new FakePicker());
        session.SaveSystemPrompt(new SystemPrompt { Name = "old", Text = "old instruction" });
        if (images)
        {
            session.Prompt = "original question";
            await session.CaptureAsync(false);
            await session.CaptureAsync(false);
            await session.FlushAsync(session.ManualTarget, () => { });
        }
        else await session.SendTranscriptAsync("original transcript");

        using var first = System.Text.Json.JsonDocument.Parse(transport.Payload!);
        var original = first.RootElement.GetProperty("messages");
        var menu = Assert.IsType<FollowUpMenu>(session.GetFollowUpMenu());
        session.Prompt = "new question";
        await session.FollowUpAsync(menu.Id, menu.Commands[1]);
        using var second = System.Text.Json.JsonDocument.Parse(transport.Payload!);
        var messages = second.RootElement.GetProperty("messages");
        Assert.Equal(4, messages.GetArrayLength());
        Assert.Equal(original[0].GetRawText(), messages[0].GetRawText());
        Assert.Equal(original[1].GetRawText(), messages[1].GetRawText());
        Assert.Equal("assistant", messages[2].GetProperty("role").GetString());
        Assert.Equal("Готово", messages[2].GetProperty("content").GetString());
        Assert.Equal("user", messages[3].GetProperty("role").GetString());
        Assert.Equal(menu.Commands[1].Text, messages[3].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.DoesNotContain("new question", transport.Payload);
        Assert.True(second.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal(2, transport.Requests);
    }

    private sealed class TestTransport : HttpMessageHandler
    {
        public string? Payload { get; private set; }
        public int Requests { get; private set; }
        public string? Token { get; private set; }
        public string? Host { get; private set; }
        public Func<Task<HttpResponseMessage>> Reply { get; set; } = Success;

        public static Task<HttpResponseMessage> Success() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"message":{"content":"Готово"}}]}""")
        });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            Payload = request.Content?.ReadAsStringAsync(token).GetAwaiter().GetResult();
            Host = request.RequestUri?.Host;
            Token = request.Headers.Authorization?.Parameter;
            return Reply();
        }
    }
}
