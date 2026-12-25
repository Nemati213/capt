using System.Text;
using System.Text.Json;
using Capt.Core;

namespace Capt.Core.Tests;

public class ChatCompletionClientTests
{
    private static JsonElement Body(string prompt, string? system)
    {
        using var request = ChatCompletionClient.BuildRequest([0xFF, 0xD8], prompt, system, "m", "sk");
        Assert.Equal("Bearer sk", request.Headers.Authorization?.ToString());
        Assert.Equal("Capt", request.Headers.GetValues("X-OpenRouter-Title").Single());
        return JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result).RootElement.Clone();
    }

    [Fact]
    public void RequestWithSystemPromptAndQuestion()
    {
        var body = Body("  вопрос ", "система");
        Assert.Equal(1200, body.GetProperty("max_tokens").GetInt32());
        var messages = body.GetProperty("messages");
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("система", messages[0].GetProperty("content").GetString());
        var parts = messages[1].GetProperty("content");
        Assert.Equal("вопрос", parts[0].GetProperty("text").GetString());
        Assert.False(parts[0].TryGetProperty("image_url", out _));
        Assert.Equal("data:image/jpeg;base64,/9g=", parts[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.False(parts[1].TryGetProperty("text", out _));
    }

    [Fact]
    public void FallbackOnlyWithoutBothPrompts()
    {
        var empty = Body("", null).GetProperty("messages");
        Assert.Equal(1, empty.GetArrayLength());
        Assert.Equal(ChatCompletionClient.DescribeFallback, empty[0].GetProperty("content")[0].GetProperty("text").GetString());

        var systemOnly = Body(" ", "s").GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(1, systemOnly.GetArrayLength());
        Assert.Equal("image_url", systemOnly[0].GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(401, "{}", "OpenRouter отклонил ключ. Проверьте его в настройках Capt.")]
    [InlineData(402, "{}", "OpenRouter сообщает, что доступный баланс или лимит ключа исчерпан.")]
    [InlineData(429, "oops", "OpenRouter ограничил частоту запросов. Повторите попытку позже.")]
    [InlineData(500, """{"error":{"message":"down"}}""", "OpenRouter (500). down")]
    [InlineData(503, "not json", "Ошибка OpenRouter (503).")]
    [InlineData(200, """{"error":{"code":402,"message":"x"}}""", "OpenRouter сообщает, что доступный баланс или лимит ключа исчерпан.")]
    [InlineData(200, "not json", "OpenRouter вернул ответ в неожиданном формате.")]
    [InlineData(200, """{"choices":[{"message":{"content":"  "}}]}""", "Модель вернула пустой ответ.")]
    public void ErrorsMatchMacMessages(int status, string body, string expected)
    {
        var error = Assert.Throws<ProviderException>(() =>
            ChatCompletionClient.ParseResponse(status, Encoding.UTF8.GetBytes(body)));
        Assert.Equal(expected, error.Message);
    }

    [Fact]
    public void AnswerIsTrimmed()
    {
        var body = """{"choices":[{"message":{"content":"  42 \n"}}]}""";
        Assert.Equal("42", ChatCompletionClient.ParseResponse(200, Encoding.UTF8.GetBytes(body)));
    }

    [Fact]
    public async Task SendsThroughHandler()
    {
        var handler = new StubHandler("""{"choices":[{"message":{"content":"ok"}}]}""");
        var client = new ChatCompletionClient(handler);
        Assert.Equal("ok", await client.AnalyzeAsync([1], "q", null, ChatCompletionClient.DefaultModel, "k"));
        Assert.Equal("https://openrouter.ai/api/v1/chat/completions", handler.Uri?.ToString());
    }

    [Theory]
    [InlineData(ApiProvider.Gemini, "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions")]
    [InlineData(ApiProvider.OpenRouter, "https://openrouter.ai/api/v1/chat/completions")]
    public async Task SendsTranscriptAsText(ApiProvider provider, string endpoint)
    {
        const string transcript = "Лекция о графах.\nОбход в ширину использует очередь.";
        const string instruction = "Выдели основной тезис.";
        var handler = new StubHandler("""{"choices":[{"message":{"content":"BFS использует очередь."}}]}""");
        var client = new ChatCompletionClient(handler, provider);

        var answer = await client.AnalyzeTextAsync(transcript, instruction, "test-model", "test-key");

        Assert.Equal("BFS использует очередь.", answer);
        Assert.Equal(endpoint, handler.Uri?.ToString());
        using var payload = JsonDocument.Parse(handler.RequestBody!);
        var messages = payload.RootElement.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal(instruction, messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        var part = Assert.Single(messages[1].GetProperty("content").EnumerateArray());
        Assert.Equal("text", part.GetProperty("type").GetString());
        Assert.Equal(transcript, part.GetProperty("text").GetString());
        Assert.False(part.TryGetProperty("image_url", out _));
    }

    [Fact]
    public async Task EmptyTranscriptDoesNotSendRequest()
    {
        var handler = new StubHandler("");
        var client = new ChatCompletionClient(handler);
        await Assert.ThrowsAsync<ArgumentException>(() => client.AnalyzeTextAsync(" \n", null, "m", "k"));
        Assert.Null(handler.Uri);
    }

    internal sealed class StubHandler(string body) : HttpMessageHandler
    {
        public Uri? Uri { get; private set; }
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Uri = request.RequestUri;
            RequestBody = await request.Content!.ReadAsStringAsync(token);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            };
        }
    }

    [Fact]
    public async Task GeminiUsesGoogleEndpointWithImageAndSystemInstruction()
    {
        var handler = new StubHandler("""{"choices":[{"message":{"content":"синий"}}]}""");
        var client = new ChatCompletionClient(handler, ApiProvider.Gemini);
        byte[] image = [0xff, 0xd8, 0xff, 0xd9];
        Assert.Equal("синий", await client.AnalyzeAsync(image, "Цвет?", "Одно слово", "gemini-2.5-flash", "test-key"));
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/openai/chat/completions", handler.Uri?.ToString());
        using var request = ChatCompletionClient.BuildRequest(image, "Цвет?", "Одно слово", "gemini-model", "test-key", ApiProvider.Gemini);
        Assert.Equal("Bearer test-key", request.Headers.Authorization?.ToString());
        Assert.False(request.Headers.Contains("X-OpenRouter-Title"));
        using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
        Assert.Equal("gemini-model", payload.RootElement.GetProperty("model").GetString());
        var messages = payload.RootElement.GetProperty("messages");
        Assert.Equal("Одно слово", messages[0].GetProperty("content").GetString());
        var parts = messages[1].GetProperty("content");
        Assert.Equal("Цвет?", parts[0].GetProperty("text").GetString());
        Assert.Equal("data:image/jpeg;base64," + Convert.ToBase64String(image),
                     parts[1].GetProperty("image_url").GetProperty("url").GetString());
    }
}

public class SettingsStoreTests
{
    [Fact]
    public void RoundTripAndCorruptFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), "capt-tests-" + Guid.NewGuid());
        var path = Path.Combine(directory, "settings.json");
        try
        {
            var store = new JsonSettingsStore(path);
            Assert.True(store.Current.EnableCaptureProtection);
            Assert.Equal(ApiProvider.Gemini, store.Current.Provider);
            var prompt = new SystemPrompt { Name = "n", Text = "t" };
            store.Update(settings =>
            {
                settings.OpenRouterModel = "m";
                settings.OpenRouterFallbackModel = "router-backup";
                settings.GeminiFallbackModel = "gemini-backup";
                settings.StealthMode = true;
                settings.EnableCaptureProtection = false;
                settings.SystemPrompts.Prompts.Add(prompt);
                settings.SystemPrompts.ActiveId = prompt.Id;
                settings.AnswerOutput.AppPositions["C:\\App.exe"] = [3, 4];
            });

            var reloaded = new JsonSettingsStore(path).Current;
            Assert.Equal(ApiProvider.Gemini, reloaded.Provider);
            Assert.Equal("m", reloaded.OpenRouterModel);
            Assert.Equal("router-backup", reloaded.OpenRouterFallbackModel);
            Assert.Equal("gemini-backup", reloaded.GeminiFallbackModel);
            Assert.True(reloaded.StealthMode);
            Assert.False(reloaded.EnableCaptureProtection);
            Assert.Equal(prompt.Id, reloaded.SystemPrompts.ActiveId);
            Assert.Equal([3, 4], reloaded.AnswerOutput.AppPositions["c:\\app.exe"]);

            File.WriteAllText(path, """{"OpenRouterModel":"legacy-model"}""");
            var legacy = new JsonSettingsStore(path).Current;
            Assert.True(legacy.EnableCaptureProtection);
            Assert.Equal(ApiProvider.OpenRouter, legacy.Provider);
            Assert.Equal("legacy-model", legacy.OpenRouterModel);
            Assert.Null(legacy.OpenRouterFallbackModel);
            Assert.Null(legacy.GeminiFallbackModel);

            File.WriteAllText(path, "{ broken");
            Assert.False(new JsonSettingsStore(path).Current.StealthMode);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}

public class CredentialKeyStoreTests
{
    [Fact]
    public void SaveLoadDeleteInSeparateTarget()
    {
        // A throwaway target, so the real Capt key is never touched.
        var store = new CredentialKeyStore("local.capt.Capt.tests." + Guid.NewGuid());
        try
        {
            Assert.Equal("", store.Load());
            store.Save("sk-тест-1");
            Assert.Equal("sk-тест-1", store.Load());
            store.Save("sk-2");
            Assert.Equal("sk-2", store.Load());
        }
        finally
        {
            store.Save("");
        }
        Assert.Equal("", store.Load());
        store.Save("");
    }
}
