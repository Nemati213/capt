using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Capt.Core;

public enum ApiProvider { OpenRouter, Gemini }

public interface IImageAnalysisClient
{
    Task<string> AnalyzeAsync(byte[] jpeg, string prompt, string? systemPrompt, string model, string apiKey,
                              CancellationToken cancellationToken = default, AnswerOptions? options = null);
}

public interface IAnalysisClient : IImageAnalysisClient
{
    Task<string> AnalyzeImagesAsync(IReadOnlyList<Screenshot> images, string prompt, string? systemPrompt,
        string model, string apiKey, CancellationToken cancellationToken, AnswerOptions? options = null) =>
        images.Count == 1 ? AnalyzeAsync(images[0].Jpeg, prompt, systemPrompt, model, apiKey, cancellationToken, options)
            : throw new ProviderException("Клиент не поддерживает несколько снимков в одном запросе.");

    Task<string> AnalyzeTextAsync(string text, string? systemPrompt, string model, string apiKey,
                                  CancellationToken cancellationToken = default, AnswerOptions? options = null);
}

public sealed class ChatCompletionClient : IAnalysisClient
{
    public const string DefaultModel = "google/gemini-3.1-flash-lite";
    public const string GeminiDefaultModel = "gemini-3.1-flash-lite";
    // Capt's common ceiling for inline requests. Providers may impose lower model-specific limits.
    internal const int MaxRequestBytes = 20_000_000;
    internal const string DescribeFallback = "Кратко опиши, что видно на снимке экрана.";
    private static readonly Uri OpenRouterEndpoint = new("https://openrouter.ai/api/v1/chat/completions");
    private static readonly Uri GeminiEndpoint = new("https://generativelanguage.googleapis.com/v1beta/openai/chat/completions");
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // HTTP JSON, never HTML. Avoid escaping Cyrillic and '+' in JPEG base64 as six-byte sequences.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly HttpClient _http;
    private readonly ApiProvider _provider;
    private readonly ModelCapabilities _capabilities;

    /// <summary>Longest pause between two parts of a streamed answer before Capt treats the stream as broken.</summary>
    internal TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public ChatCompletionClient(ApiProvider provider) : this(new SocketsHttpHandler
        { UseCookies = false, AllowAutoRedirect = false }, provider) { }

    public ChatCompletionClient(HttpMessageHandler handler, ApiProvider provider = ApiProvider.OpenRouter)
    {
        _provider = provider;
        // With a stream the timeout covers the wait for headers. Later pauses use IdleTimeout.
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        _capabilities = new ModelCapabilities(_http, provider);
    }

    public Task<string> AnalyzeAsync(byte[] jpeg, string prompt, string? systemPrompt, string model, string apiKey,
                                     CancellationToken cancellationToken = default, AnswerOptions? options = null) =>
        SendImagesAsync([jpeg], prompt, systemPrompt, model, apiKey, options ?? AnswerOptions.Notes, cancellationToken);

    public async Task<string> AnalyzeTextAsync(string text, string? systemPrompt, string model, string apiKey,
                                               CancellationToken cancellationToken = default, AnswerOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= AnswerOptions.Notes;
        CheckSize((long)text.Length + (systemPrompt?.Length ?? 0));
        using var request = await Task.Run(() => BuildRequest([new Part("text", text, null)], systemPrompt,
            model, apiKey, _provider, options), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return await SendAsync(request, options.Stream, cancellationToken).ConfigureAwait(false);
    }

    public Task<string> AnalyzeImagesAsync(IReadOnlyList<Screenshot> images, string prompt, string? systemPrompt,
        string model, string apiKey, CancellationToken cancellationToken, AnswerOptions? options = null) =>
        SendImagesAsync(images.Select(i => i.Jpeg).ToArray(), prompt, systemPrompt, model, apiKey,
            options ?? AnswerOptions.Notes, cancellationToken);

    private async Task<string> SendImagesAsync(byte[][] images, string prompt, string? systemPrompt,
        string model, string apiKey, AnswerOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (images.Length == 0 || images.Any(i => i.Length == 0))
            throw new RequestValidationException("Нет данных снимка. Повторите захват.");
        // Reject obviously oversized inputs before allocating any base64 strings.
        CheckSize(images.Sum(i => 4L * ((i.LongLength + 2) / 3)) + prompt.Length + (systemPrompt?.Length ?? 0));
        await _capabilities.CheckImagesAsync(model, cancellationToken).ConfigureAwait(false);
        using var request = await Task.Run(() => BuildImages(images, prompt, systemPrompt,
            model, apiKey, _provider, options), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return await SendAsync(request, options.Stream, cancellationToken).ConfigureAwait(false);
    }

    private static void CheckSize(long bytes)
    {
        if (bytes > MaxRequestBytes)
            throw new RequestValidationException("Запрос превышает лимит Capt в 20 МБ с учётом кодирования. " +
                "Уберите часть снимков или сократите текст.");
    }

    private async Task<string> SendAsync(HttpRequestMessage request, AnswerStream? stream,
                                         CancellationToken cancellationToken)
    {
        int status;
        byte[] body;
        try
        {
            using var response = await _http.SendAsync(request, stream is null
                ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            status = (int)response.StatusCode;
            if (stream is not null && response.IsSuccessStatusCode &&
                response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                return await ReadEventsAsync(response, stream, cancellationToken).ConfigureAwait(false);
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
        // A provider or proxy may ignore "stream". Its whole answer then arrives as one part.
        var (answer, finish) = ParseCompletion(status, body, _provider);
        if (stream is not null)
        {
            stream.Append(answer);
            if (finish == "length") stream.MarkTruncated();
        }
        return answer;
    }

    private async Task<string> ReadEventsAsync(HttpResponseMessage response, AnswerStream stream,
                                               CancellationToken cancellationToken)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var finished = false;
        try
        {
            idle.CancelAfter(IdleTimeout);
            await using var body = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
            using var reader = new StreamReader(body, Encoding.UTF8);
            var data = new StringBuilder();
            while (!finished)
            {
                idle.CancelAfter(IdleTimeout);
                var line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false);
                if (line is null) break;
                if (line.Length == 0)
                {
                    if (data.Length > 0) finished = Dispatch(data.ToString(), stream);
                    data.Clear();
                }
                // Lines starting with ':' are keep-alive comments. Fields other than data are not used.
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (data.Length > 0) data.Append('\n');
                    data.Append(line.AsSpan(line.Length > 5 && line[5] == ' ' ? 6 : 5));
                }
            }
            if (!finished && data.Length > 0) finished = Dispatch(data.ToString(), stream);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ProviderException($"{_provider} перестал присылать ответ.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            throw new ProviderException($"Связь с {_provider} прервалась. {error.Message}");
        }
        if (!finished) throw new ProviderException($"Связь с {_provider} прервалась до конца ответа.");
        var answer = stream.Text.Trim();
        if (answer.Length == 0) throw new ProviderException("Модель вернула пустой ответ.");
        return answer;
    }

    /// <summary>Applies one server-sent event. Returns true once the answer is finished.</summary>
    private bool Dispatch(string data, AnswerStream stream)
    {
        if (data.Trim() == "[DONE]") return true;
        StreamChunk? chunk;
        try { chunk = JsonSerializer.Deserialize<StreamChunk>(data); }
        catch (JsonException) { chunk = null; }
        if (chunk is null) throw new ProviderException($"{_provider} прислал часть ответа в неожиданном формате.");
        if (chunk.Error is { } error)
            throw ProviderException.RequestFailed(_provider, error.Code ?? 502, error.Message);
        if (chunk.Choices?.FirstOrDefault() is not { } choice) return false;
        if (choice.Delta?.Content is { } text) stream.Append(text);
        switch (choice.FinishReason)
        {
            case null: return false;
            case "error": throw new ProviderException($"{_provider} прервал ответ.");
            case "length": stream.MarkTruncated(); return true;
            default: return true;
        }
    }

    internal static HttpRequestMessage BuildRequest(byte[] jpeg, string prompt, string? systemPrompt, string model,
                                                    string apiKey, ApiProvider provider = ApiProvider.OpenRouter,
                                                    AnswerOptions? options = null) =>
        BuildImages([jpeg], prompt, systemPrompt, model, apiKey, provider, options ?? AnswerOptions.Notes);

    private static HttpRequestMessage BuildImages(IEnumerable<byte[]> images, string prompt, string? systemPrompt,
                                                   string model, string apiKey, ApiProvider provider,
                                                   AnswerOptions options)
    {
        var question = prompt.Trim();
        var userText = question.Length == 0 && systemPrompt is null ? DescribeFallback : question;
        var parts = new List<Part>();
        if (userText.Length > 0) parts.Add(new Part("text", userText, null));
        foreach (var jpeg in images)
            parts.Add(new Part("image_url", null, new ImageUrl("data:image/jpeg;base64," + Convert.ToBase64String(jpeg))));
        return BuildRequest(parts, systemPrompt, model, apiKey, provider, options);
    }

    private static HttpRequestMessage BuildRequest(List<Part> parts, string? systemPrompt, string model,
                                                   string apiKey, ApiProvider provider, AnswerOptions options)
    {
        var messages = new List<object>();
        var system = options.Length.Hint() is { } hint
            ? string.IsNullOrWhiteSpace(systemPrompt) ? hint : systemPrompt + "\n\n" + hint
            : systemPrompt;
        if (system is not null) messages.Add(new SystemMessage(system));
        foreach (var turn in options.History)
        {
            messages.Add(new UserMessage([new Part("text", turn.Question, null)]));
            messages.Add(new AssistantMessage(turn.Answer));
        }
        messages.Add(new UserMessage(parts));
        if (options.FollowUp is { } last)
        {
            messages.Add(new AssistantMessage(last.Answer));
            messages.Add(new UserMessage([new Part("text", last.Instruction, null)]));
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(new CompletionRequest(model, messages,
            options.Length.MaxTokens(), options.Stream is null ? null : true), JsonOptions);
        CheckSize(payload.LongLength);
        var endpoint = provider switch
        {
            ApiProvider.Gemini => GeminiEndpoint,
            ApiProvider.OpenRouter => OpenRouterEndpoint,
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new ByteArrayContent(payload)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        if (provider == ApiProvider.OpenRouter) request.Headers.Add("X-OpenRouter-Title", "Capt");
        return request;
    }

    internal static string ParseResponse(int status, byte[] body, ApiProvider provider = ApiProvider.OpenRouter) =>
        ParseCompletion(status, body, provider).Text;

    private static (string Text, string? Finish) ParseCompletion(int status, byte[] body, ApiProvider provider)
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

        var choice = completion.Choices?.FirstOrDefault();
        var answer = choice?.Message?.Content?.Trim();
        if (string.IsNullOrEmpty(answer)) throw new ProviderException("Модель вернула пустой ответ.");
        return (answer, choice!.FinishReason);
    }

    private sealed record CompletionRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("messages")] List<object> Messages,
        [property: JsonPropertyName("max_tokens")] int MaxTokens,
        [property: JsonPropertyName("stream")] bool? Stream);

    private sealed record SystemMessage([property: JsonPropertyName("content")] string Content)
    {
        [JsonPropertyName("role")] public string Role => "system";
    }

    private sealed record AssistantMessage([property: JsonPropertyName("content")] string Content)
    {
        [JsonPropertyName("role")] public string Role => "assistant";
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
        [JsonPropertyName("finish_reason")] public string? FinishReason { get; set; }
    }

    private sealed class ChoiceMessage
    {
        [JsonPropertyName("content")] public string? Content { get; set; }
    }

    private sealed class StreamChunk
    {
        [JsonPropertyName("choices")] public List<StreamChoice>? Choices { get; set; }
        [JsonPropertyName("error")] public ApiError? Error { get; set; }
    }

    private sealed class StreamChoice
    {
        [JsonPropertyName("delta")] public ChoiceMessage? Delta { get; set; }
        [JsonPropertyName("finish_reason")] public string? FinishReason { get; set; }
    }

    private sealed class ApiError
    {
        [JsonPropertyName("code")] public int? Code { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
    }
}

internal sealed class RequestValidationException(string message) : ProviderException(message);

public class ProviderException(string message) : Exception(message)
{
    internal int? StatusCode { get; private init; }
    internal static ProviderException RequestFailed(ApiProvider provider, int status, string? message) => new(status switch
    {
        401 => $"{provider} отклонил ключ. Проверьте его в настройках Capt.",
        402 => $"{provider} сообщает, что доступный баланс или лимит ключа исчерпан.",
        // OpenRouter passes on refusals of the model's own provider, for example a regional block.
        403 => $"{provider} (403). " + (string.IsNullOrEmpty(message) ? "" : message.TrimEnd('.') + ". ") +
               "Разработчик модели отклонил запрос, например из-за региона. Выберите в настройках модель другого разработчика.",
        413 => $"{provider} отклонил слишком большой запрос. Уберите часть снимков или сократите текст.",
        400 when message?.Contains("context length", StringComparison.OrdinalIgnoreCase) == true ||
                 message?.Contains("token limit", StringComparison.OrdinalIgnoreCase) == true =>
            $"Запрос не помещается в контекст модели {provider}. Сократите текст или выберите модель с большим контекстом.",
        429 when provider == ApiProvider.Gemini => "Gemini сообщает о превышении квоты или лимита частоты запросов. Проверьте лимиты в Google AI Studio.",
        429 => $"{provider} ограничил частоту запросов. Повторите попытку позже.",
        _ when !string.IsNullOrEmpty(message) => $"{provider} ({status}). {message}",
        _ => $"Ошибка {provider} ({status})."
    }) { StatusCode = status };
}
