namespace Capt.Core;

public sealed partial class CaptureSession
{
    // A one-shot diagnostic, unrelated to the user's inputs, result, retries or clipboard.
    public async Task<string> CheckProviderAsync(byte[]? testImage, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (IsUpdatingKey) return "Дождитесь загрузки или сохранения ключа.";
        if (CanSaveKey) return "Сначала сохраните изменения ключа.";
        if (testImage is not null && !IsIdle) return "Дождитесь завершения текущего запроса.";
        var provider = Provider;
        var model = AnalysisRequest.ResolveModel(_settings.Current, provider);
        var connection = Connection;
        var label = $"{provider} · {model}";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        string key;
        try
        {
            key = await Task.Run(connection.Keys.Load, limit.Token).WaitAsync(limit.Token);
        }
        catch (Exception) when (!cancellation.IsCancellationRequested)
        {
            return $"{provider} · не удалось прочитать ключ из хранилища Windows.";
        }

        cancellation.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(key)) return $"{provider} · сохраните API-ключ.";
        if (_didLoadKey && key != ApiKey) return $"{provider} · ключ изменился в Windows. Перезапустите Capt.";
        if (testImage is null) return $"{provider} · ключ сохранён. Доступ к модели не проверялся.";
        if (!IsIdle || IsUpdatingKey || CanSaveKey || Provider != provider ||
            AnalysisRequest.ResolveModel(_settings.Current, provider) != model)
            return "Параметры или состояние Capt изменились. Повторите проверку.";

        try
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var response = await connection.Client.AnalyzeAsync(testImage, "Ответь одним словом OK.", null,
                model, key, limit.Token, new(AnswerLength.Short, new AnswerStream()));
            limit.Token.ThrowIfCancellationRequested();
            return string.IsNullOrWhiteSpace(response) ? $"{label} · пустой ответ." :
                $"{label} · ответ за {timer.Elapsed.TotalSeconds:0.0} с.";
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return $"{label} · нет ответа за 25 секунд. Проверьте сеть.";
        }
        catch (RequestValidationException error)
        {
            // Generated locally by the image capability check, before sending the picture.
            return $"{provider} · {error.Message}";
        }
        catch (ProviderException error)
        {
            // Provider error bodies can echo request data. Only display known status codes.
            return $"{label} · " + (error.StatusCode switch
            {
                401 => "ключ отклонён. Сохраните действующий ключ.",
                402 => "проверьте баланс и лимит ключа.",
                403 => "доступ запрещён. Проверьте разрешения ключа и модели.",
                404 => "модель недоступна. Проверьте её название.",
                429 => "исчерпан лимит запросов. Повторите позже.",
                _ => "нет ответа. Проверьте сеть и название модели."
            });
        }
        catch (Exception) when (!cancellation.IsCancellationRequested)
        {
            return $"{label} · не удалось выполнить проверку. Проверьте подключение к сети.";
        }
    }
}
