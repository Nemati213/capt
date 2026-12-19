using System.Text.Json;
using System.Text.Json.Serialization;

namespace Capt.Core;

/// <summary>Check image inputs before sending attachments. The public catalog request carries no key or user data.</summary>
internal sealed class ModelCapabilities(HttpClient http, ApiProvider provider)
{
    private sealed record Catalog([property: JsonPropertyName("data")] List<RouterModel>? Models);
    private sealed record RouterModel([property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("architecture")] Architecture? Architecture);
    private sealed record Architecture([property: JsonPropertyName("input_modalities")] string[]? Inputs,
        [property: JsonPropertyName("output_modalities")] string[]? Outputs);

    private sealed record Cache(DateTimeOffset Expires, Dictionary<string, Architecture> Models);
    private volatile Cache? _cache;

    // The Gemini models.get schema lists generation methods, not accepted input modalities.
    // Use documented text-output vision models, never infer image support from "gemini-" alone.
    private static readonly HashSet<string> GeminiVision = new(StringComparer.Ordinal)
    {
        ChatCompletionClient.GeminiDefaultModel, "gemini-3.1-flash-lite-preview",
        "gemini-3.1-pro-preview", "gemini-3-flash-preview", "gemini-3.5-flash", "gemini-3.5-flash-lite",
        "gemini-3.6-flash", "gemini-3.8-flash",
        "gemini-2.5-flash", "gemini-2.5-flash-lite", "gemini-2.5-pro",
        "gemini-2.0-flash", "gemini-2.0-flash-lite", "gemini-flash-latest", "gemini-flash-lite-latest",
        "gemini-pro-latest", "gemini-helium", "gemini-4-carbon", "gemini-4-hydrogen", "gemini-4-neon"
    };

    internal async Task CheckImagesAsync(string model, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (provider == ApiProvider.Gemini)
        {
            if (!GeminiVision.Contains(model))
                throw new RequestValidationException($"Capt не может подтвердить поддержку снимков у модели {model}. " +
                    $"Выберите модель Gemini для изображений, например {ChatCompletionClient.GeminiDefaultModel}.");
            return;
        }
        if (model == ChatCompletionClient.DefaultModel) return;
        var catalog = _cache;
        if (catalog is null || catalog.Expires <= DateTimeOffset.UtcNow)
        {
            catalog = await LoadAsync(cancellation).ConfigureAwait(false);
            _cache = catalog;
        }
        if (!catalog.Models.TryGetValue(model, out var info))
            throw new RequestValidationException($"Модель {model} не найдена в каталоге OpenRouter. Проверьте ID модели.");
        if (info.Inputs?.Contains("image") != true || info.Inputs.Contains("text") == false ||
            info.Outputs?.Contains("text") != true)
            throw new RequestValidationException($"Модель {model} не поддерживает запрос со снимками и текстовым ответом. " +
                "Выберите другую модель OpenRouter.");
    }

    private async Task<Cache> LoadAsync(CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await http.GetAsync("https://openrouter.ai/api/v1/models",
                HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var data = await JsonSerializer.DeserializeAsync<Catalog>(stream, cancellationToken: timeout.Token)
                .ConfigureAwait(false);
            if (data?.Models is not { Count: > 0 } entries) throw new JsonException();
            var models = new Dictionary<string, Architecture>(StringComparer.Ordinal);
            foreach (var item in entries)
                if (item is { Id: { } id, Architecture: { } architecture }) models[id] = architecture;
            if (models.Count == 0) throw new JsonException();
            return new Cache(DateTimeOffset.UtcNow.AddHours(1), models);
        }
        catch (Exception e) when (!cancellation.IsCancellationRequested &&
            e is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            throw new RequestValidationException("Не удалось проверить каталог моделей OpenRouter. " +
                "Снимки не отправлены. Проверьте соединение и повторите отправку.");
        }
    }
}
