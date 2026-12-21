namespace Capt.Core;

/// <summary>Only the destination and input counts belong in the confirmation, never the input itself.</summary>
public sealed record FallbackOffer(ApiProvider Provider, string OriginalModel, string Model,
                                   int Images, int Texts, bool MaySplit);

public sealed partial class CaptureSession
{
    // Fresh identity even when a normal retry of the same request fails inside a modal dialog.
    private object? _fallbackAttempt;
    private bool _confirmingFallback;

    private string FallbackFor(ApiProvider provider) => (provider == ApiProvider.Gemini
        ? _settings.Current.GeminiFallbackModel : _settings.Current.OpenRouterFallbackModel) ?? "";

    public string FallbackModel
    {
        get => FallbackFor(Provider);
        set
        {
            if (value == FallbackModel) return;
            _settings.Update(settings =>
            {
                if (Provider == ApiProvider.Gemini) settings.GeminiFallbackModel = value;
                else settings.OpenRouterFallbackModel = value;
            });
            Raise();
            Raise(nameof(FallbackHint));
            Raise(nameof(CanRetryWithFallback));
        }
    }

    public string FallbackHint => string.IsNullOrWhiteSpace(FallbackModel)
        ? "Укажите ID другой модели этого провайдера. Пустое поле отключает запасную модель."
        : SameModel(FallbackModel.Trim(), AnalysisRequest.ResolveModel(_settings.Current, Provider))
            ? "Модель совпадает с основной. Укажите другой ID для повтора."
            : "После ошибки Capt предложит отдельный повтор. Отправка только с подтверждением.";

    private static bool SameModel(string first, string second) =>
        string.Equals(first, second.Trim(), StringComparison.OrdinalIgnoreCase);

    private string? RetryModel
    {
        get
        {
            if (!CanRetryAnalysis || _fallbackAttempt is null || _retry is not { } job) return null;
            var model = FallbackFor(job.Provider).Trim();
            return model.Length == 0 || SameModel(model, job.Model) ? null : model;
        }
    }

    public bool CanRetryWithFallback => RetryModel is not null;

    public Task RetryWithFallbackAsync(Func<FallbackOffer, bool> confirm, Action? starting = null)
    {
        if (_confirmingFallback || RetryModel is not { } model || _retry is not { } job)
            return Task.CompletedTask;

        var attempt = _fallbackAttempt;
        var (images, texts, split) = job switch
        {
            BufferAnalysis b => (b.Images.Count, b.Saved.Count + (b.Fragment is null ? 0 : 1), b.MaySplit),
            TranscriptAnalysis t => (0, 1, t.MaySplit),
            FollowUpAnalysis f => (f.Input.Images.Count, f.Input.Texts, false),
            _ => (1, 0, false)
        };
        _confirmingFallback = true;
        try
        {
            if (!confirm(new(job.Provider, job.Model, model, images, texts, split))) return Task.CompletedTask;
        }
        finally { _confirmingFallback = false; }

        // A modal dialog still pumps messages. Never apply consent to another failure or model.
        if (attempt != _fallbackAttempt || job != _retry || model != RetryModel) return Task.CompletedTask;
        return EnqueueAnalysis(job, starting, model);
    }
}
