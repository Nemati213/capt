using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Capt.Core;

public enum ApiProvider { OpenRouter, Gemini }

public interface IImageAnalysisClient
{
    Task<string> AnalyzeAsync(byte[] jpeg, string prompt, string? systemPrompt, string model, string apiKey,
                              CancellationToken cancellationToken = default);
}

public interface IAnalysisClient : IImageAnalysisClient
{
    Task<string> AnalyzeImagesAsync(IReadOnlyList<Screenshot> images, string prompt, string? systemPrompt,
        string model, string apiKey, CancellationToken cancellationToken) =>
        images.Count == 1 ? AnalyzeAsync(images[0].Jpeg, prompt, systemPrompt, model, apiKey, cancellationToken)
            : throw new ProviderException("Клиент не поддерживает несколько снимков в одном запросе.");

    Task<string> AnalyzeTextAsync(string text, string? systemPrompt, string model, string apiKey,
                                  CancellationToken cancellationToken = default);
}

public sealed class ChatCompletionClient : IAnalysisClient
{
    public const string DefaultModel = "google/gemini-3.1-flash-lite";
    public const string GeminiDefaultModel = "gemini-3.1-flash-lite";
    internal const string DescribeFallback = "Кратко опиши, что видно на снимке экрана.";
    private static readonly Uri OpenRouterEndpoint = new("https://openrouter.ai/api/v1/chat/completions");
    private static readonly Uri GeminiEndpoint = new("https://generativelanguage.googleapis.com/v1beta/openai/chat/completions");
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;
    private readonly ApiProvider _provider;

    public ChatCompletionClient(ApiProvider provider) : this(new SocketsHttpHandler
        { UseCookies = false, AllowAutoRedirect = false }, provider) { }

    public ChatCompletionClient(HttpMessageHandler handler, ApiProvider provider = ApiProvider.OpenRouter)
    {
        _provider = provider;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
    }

    public async Task<string> AnalyzeAsync(byte[] jpeg, string prompt, string? systemPrompt, string model, string apiKey,
                                           CancellationToken cancellationToken = default)
    {
        using var request = BuildRequest(jpeg, prompt, systemPrompt, model, apiKey, _provider);
        return await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> AnalyzeTextAsync(string text, string? systemPrompt, string model, string apiKey,
                                               CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        using var request = BuildRequest([new Part("text", text, null)], systemPrompt, model, apiKey, _provider);
        return await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> AnalyzeImagesAsync(IReadOnlyList<Screenshot> images, string prompt, string? systemPrompt,
        string model, string apiKey, CancellationToken cancellationToken)
    {
        if (images.Count == 0) throw new ArgumentException("Нет снимков.", nameof(images));
        using var request = await Task.Run(() => BuildImages(images.Select(i => i.Jpeg), prompt, systemPrompt,
            model, apiKey, _provider), cancellationToken).ConfigureAwait(false);
        return await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        int status;
        byte[] body;
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            status = (int)response.StatusCode;
            body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ProviderException($"{_provider} не ответил вовремя. Повторите попытку.");
        }
        catch (HttpRequestException error)
        {
            throw new ProviderException($"Не удалось связаться с {_provider}. {error.Message}");
        }
        return ParseResponse(status, body, _provider);
    }

    internal static HttpRequestMessage BuildRequest(byte[] jpeg, string prompt, string? systemPrompt, string model,
                                                    string apiKey, ApiProvider provider = ApiProvider.OpenRouter) =>
        BuildImages([jpeg], prompt, systemPrompt, model, apiKey, provider);

    private static HttpRequestMessage BuildImages(IEnumerable<byte[]> images, string prompt, string? systemPrompt,
                                                   string model, string apiKey, ApiProvider provider)
    {
        var question = prompt.Trim();
        var userText = question.Length == 0 && systemPrompt is null ? DescribeFallback : question;
        var parts = new List<Part>();
        if (userText.Length > 0) parts.Add(new Part("text", userText, null));
        foreach (var jpeg in images)
            parts.Add(new Part("image_url", null, new ImageUrl("data:image/jpeg;base64," + Convert.ToBase64String(jpeg))));
        return BuildRequest(parts, systemPrompt, model, apiKey, provider);
    }

    private static HttpRequestMessage BuildRequest(List<Part> parts, string? systemPrompt, string model,
                                                   string apiKey, ApiProvider provider)
    {
        var messages = new List<object>();
        if (systemPrompt is not null) messages.Add(new SystemMessage(systemPrompt));
        messages.Add(new UserMessage(parts));

        var payload = JsonSerializer.Serialize(new CompletionRequest(model, messages), JsonOptions);
        var endpoint = provider switch
        {
            ApiProvider.Gemini => GeminiEndpoint,
            ApiProvider.OpenRouter => OpenRouterEndpoint,
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        if (provider == ApiProvider.OpenRouter) request.Headers.Add("X-OpenRouter-Title", "Capt");
        return request;
    }

    internal static string ParseResponse(int status, byte[] body, ApiProvider provider = ApiProvider.OpenRouter)
    {
        CompletionResponse? completion;
        try
        {
            completion = JsonSerializer.Deserialize<CompletionResponse>(body);
        }
        catch (JsonException)
        {
            completion = null;
        }

        if (status is < 200 or >= 300)
            throw ProviderException.RequestFailed(provider, status, completion?.Error?.Message);
        if (completion?.Error is { } error)
            throw ProviderException.RequestFailed(provider, error.Code ?? status, error.Message);
        if (completion is null)
            throw new ProviderException($"{provider} вернул ответ в неожиданном формате.");

        var answer = completion.Choices?.FirstOrDefault()?.Message?.Content?.Trim();
        if (string.IsNullOrEmpty(answer)) throw new ProviderException("Модель вернула пустой ответ.");
        return answer;
    }

    private sealed record CompletionRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("messages")] List<object> Messages)
    {
        [JsonPropertyName("max_tokens")] public int MaxTokens => 1200;
    }

    private sealed record SystemMessage([property: JsonPropertyName("content")] string Content)
    {
        [JsonPropertyName("role")] public string Role => "system";
    }

    private sealed record UserMessage([property: JsonPropertyName("content")] List<Part> Content)
    {
        [JsonPropertyName("role")] public string Role => "user";
    }

    private sealed record Part(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("image_url")] ImageUrl? ImageUrl);

    private sealed record ImageUrl([property: JsonPropertyName("url")] string Url);

    private sealed class CompletionResponse
    {
        [JsonPropertyName("choices")] public List<Choice>? Choices { get; set; }
        [JsonPropertyName("error")] public ApiError? Error { get; set; }
    }

    private sealed class Choice
    {
        [JsonPropertyName("message")] public ChoiceMessage? Message { get; set; }
    }

    private sealed class ChoiceMessage
    {
        [JsonPropertyName("content")] public string? Content { get; set; }
    }

    private sealed class ApiError
    {
        [JsonPropertyName("code")] public int? Code { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
    }
}

public sealed class ProviderException(string message) : Exception(message)
{
    internal static ProviderException RequestFailed(ApiProvider provider, int status, string? message) => new(status switch
    {
        401 => $"{provider} отклонил ключ. Проверьте его в настройках Capt.",
        402 => $"{provider} сообщает, что доступный баланс или лимит ключа исчерпан.",
        429 when provider == ApiProvider.Gemini => "Gemini сообщает о превышении квоты или лимита частоты запросов. Проверьте лимиты в Google AI Studio.",
        429 => $"{provider} ограничил частоту запросов. Повторите попытку позже.",
        _ when !string.IsNullOrEmpty(message) => $"{provider} ({status}). {message}",
        _ => $"Ошибка {provider} ({status})."
    });
}
