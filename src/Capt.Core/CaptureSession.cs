namespace Capt.Core;

public enum CaptureActivity
{
    Selecting,
    Capturing,
    Sending
}

public enum StealthStatus
{
    Waiting,
    Dragging,
    Sending,
    Ready,
    Failed
}

public static class StealthStatusExtensions
{
    /// <summary>The short label shown in place of the Capt icon.</summary>
    public static string Code(this StealthStatus status) => status switch
    {
        StealthStatus.Waiting => "Wt",
        StealthStatus.Dragging => "InP",
        StealthStatus.Sending => "Snd",
        StealthStatus.Ready => "Rdy",
        StealthStatus.Failed => "Fuk",
        _ => ""
    };
}

public sealed record ProviderConnection(IApiKeyStore Keys, IAnalysisClient Client);

/// <summary>
/// State of the capture, key and answer. All members are used from the UI thread;
/// awaited work resumes there through the UI synchronization context.
/// </summary>
public sealed class CaptureSession : ObservableObject
{
    public static readonly TimeSpan FailedStatusDuration = TimeSpan.FromSeconds(5);

    private readonly ISettingsStore _settings;
    private readonly ProviderConnection _openRouter;
    private readonly ProviderConnection _gemini;
    private ProviderConnection ConnectionFor(ApiProvider provider) => provider == ApiProvider.Gemini ? _gemini : _openRouter;
    private ProviderConnection Connection => ConnectionFor(Provider);
    private readonly IScreenCapture _screenCapture;
    private readonly IRegionPicker _regionPicker;
    private readonly TimeSpan _failedStatusDuration;

    private string _prompt = "";
    private string _draftApiKey = "";
    private string _apiKey = "";
    private bool _isUpdatingKey;
    private string? _keyStoreError;
    private Screenshot? _screenshot;
    private string? _answer;
    private CaptureActivity? _activity;
    private string? _errorMessage;
    private bool _isStealthEnabled;
    private StealthStatus? _stealthStatus;
    private bool _didLoadKey;
    private CancellationTokenSource? _errorReset;
    private CancellationTokenSource? _transcriptCancellation;
    private TranscriptAnalysis? _retryTranscript;
    private string? _transcriptProgress;
    private bool _transcriptCancelled;
    private string? _savedSummary;
    private string? _summaryError;
    public string? SavedSummary { get => _savedSummary; private set => Set(ref _savedSummary, value); }
    public string? SummaryError { get => _summaryError; private set => Set(ref _summaryError, value); }

    public CaptureSession(ISettingsStore settings, ProviderConnection openRouter, ProviderConnection gemini,
                          IScreenCapture screenCapture, IRegionPicker regionPicker,
                          TimeSpan? failedStatusDuration = null)
    {
        _settings = settings;
        _openRouter = openRouter;
        _gemini = gemini;
        _screenCapture = screenCapture;
        _regionPicker = regionPicker;
        _failedStatusDuration = failedStatusDuration ?? FailedStatusDuration;
        Provider = settings.Current.Provider == ApiProvider.Gemini ? ApiProvider.Gemini : ApiProvider.OpenRouter;
        _isStealthEnabled = settings.Current.StealthMode;
    }

    public string Prompt
    {
        get => _prompt;
        set => Set(ref _prompt, value);
    }

    public string DraftApiKey
    {
        get => _draftApiKey;
        set
        {
            if (Set(ref _draftApiKey, value)) RaiseKeyState();
        }
    }

    public ApiProvider Provider { get; private set; }
    public int TickerSpeed
    {
        get => _settings.Current.AnswerOutput.StatusItemScrollSpeed is >= 12 and <= 96 and int speed ? speed : 42;
        set
        {
            var speed = Math.Clamp(value, 12, 96);
            if (speed == TickerSpeed) return;
            _settings.Update(settings => settings.AnswerOutput.StatusItemScrollSpeed = speed);
            Raise(nameof(TickerSpeed));
        }
    }
    public string DefaultModel => Provider == ApiProvider.Gemini
        ? ChatCompletionClient.GeminiDefaultModel : ChatCompletionClient.DefaultModel;

    public bool CanChangeProvider => IsIdle && !IsUpdatingKey && !IsStealthEnabled;

    public async Task SelectProviderAsync(ApiProvider provider)
    {
        if (!Enum.IsDefined(provider)) throw new ArgumentOutOfRangeException(nameof(provider));
        if (Provider == provider || !CanChangeProvider) return;
        ForgetTranscript();
        ApiKey = "";
        DraftApiKey = "";
        _didLoadKey = false;
        KeyStoreError = null;
        ErrorMessage = null;
        Answer = null;
        Provider = provider;
        _settings.Update(settings => settings.Provider = provider);
        Raise(nameof(Provider));
        Raise(nameof(DefaultModel));
        Raise(nameof(Model));
        await LoadApiKeyIfNeededAsync();
    }

    public string Model
    {
        get => (Provider == ApiProvider.Gemini ? _settings.Current.GeminiModel : _settings.Current.OpenRouterModel) ?? DefaultModel;
        set
        {
            if (value == Model) return;
            ForgetTranscript();
            _settings.Update(settings =>
            {
                if (Provider == ApiProvider.Gemini) settings.GeminiModel = value;
                else settings.OpenRouterModel = value;
            });
            Raise(nameof(Model));
        }
    }

    public string ApiKey
    {
        get => _apiKey;
        private set
        {
            if (Set(ref _apiKey, value)) RaiseKeyState();
        }
    }

    public bool IsUpdatingKey
    {
        get => _isUpdatingKey;
        private set
        {
            if (!Set(ref _isUpdatingKey, value)) return;
            RaiseKeyState();
            Raise(nameof(CanToggleStealth));
            Raise(nameof(CanChangeProvider));
        }
    }

    public string? KeyStoreError
    {
        get => _keyStoreError;
        private set => Set(ref _keyStoreError, value);
    }

    public Screenshot? Screenshot
    {
        get => _screenshot;
        private set
        {
            if (!Set(ref _screenshot, value)) return;
            Raise(nameof(CanSend));
            Raise(nameof(ResultStatus));
        }
    }

    public string? Answer
    {
        get => _answer;
        private set
        {
            if (Set(ref _answer, value)) RaiseResult();
        }
    }

    public CaptureActivity? Activity
    {
        get => _activity;
        private set
        {
            if (!Set(ref _activity, value)) return;
            Raise(nameof(CanSend));
            Raise(nameof(CanToggleStealth));
            Raise(nameof(IsIdle));
            Raise(nameof(CanChangeProvider));
            Raise(nameof(IsSelecting));
            Raise(nameof(IsCapturing));
            Raise(nameof(IsSending));
            RaiseResult();
        }
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (Set(ref _errorMessage, value)) RaiseResult();
        }
    }

    public string ResultStatus => Activity switch
    {
        CaptureActivity.Selecting => "Выбор области…",
        CaptureActivity.Capturing => "Захват снимка…",
        CaptureActivity.Sending => _transcriptProgress ?? $"Ожидаем ответ {Provider}…",
        _ when _transcriptCancelled => "Запрос отменён",
        _ when ErrorMessage is not null => "Ошибка",
        _ when Answer is not null && SavedSummary is not null => "Конспект сохранён в истории",
        _ when Answer is not null => "Ответ готов",
        _ when Screenshot is not null => "Снимок готов к отправке",
        _ => "Ожидание снимка"
    };

    public string ResultText => IsIdle ? ErrorMessage ?? Answer ?? "" : "";

    private void RaiseResult()
    {
        Raise(nameof(ResultStatus));
        Raise(nameof(ResultText));
        Raise(nameof(CanCancelTranscript));
        Raise(nameof(CanRetryTranscript));
        Raise(nameof(TranscriptProgress));
    }

    public bool IsStealthEnabled
    {
        get => _isStealthEnabled;
        private set
        {
            if (Set(ref _isStealthEnabled, value)) Raise(nameof(CanChangeProvider));
        }
    }

    public StealthStatus? StealthStatus
    {
        get => _stealthStatus;
        private set => Set(ref _stealthStatus, value);
    }

    public bool HasKey => ApiKey.Length > 0;
    public string TrimmedDraftKey => DraftApiKey.Trim();
    public bool CanSaveKey => !IsUpdatingKey && TrimmedDraftKey != ApiKey;
    public bool CanSend => Screenshot is not null && HasKey && !IsUpdatingKey && Activity is null;
    public bool CanToggleStealth => IsIdle && !IsUpdatingKey;
    public bool IsIdle => Activity is null;
    public bool IsSelecting => Activity == CaptureActivity.Selecting;
    public bool IsCapturing => Activity == CaptureActivity.Capturing;
    public bool IsSending => Activity == CaptureActivity.Sending;
    public bool CanCancelTranscript => _transcriptCancellation is { IsCancellationRequested: false };
    public bool CanRetryTranscript => _retryTranscript is not null && CaptAction.SendTranscript.IsEnabled(this);
    public string? TranscriptProgress => _transcriptProgress;

    public IReadOnlyList<SystemPrompt> SystemPrompts => _settings.Current.SystemPrompts.Prompts;

    public SystemPrompt? ActiveSystemPrompt =>
        SystemPrompts.FirstOrDefault(prompt => prompt.Id == _settings.Current.SystemPrompts.ActiveId);

    public void SelectSystemPrompt(Guid? id) => UpdateSystemPrompts(preferences => preferences.ActiveId = id);

    /// <summary>Adds or replaces the prompt and makes it active. Prompts without a name or text are ignored.</summary>
    public void SaveSystemPrompt(SystemPrompt prompt)
    {
        var saved = new SystemPrompt { Id = prompt.Id, Name = prompt.Name.Trim(), Text = prompt.Text.Trim() };
        if (saved.Name.Length == 0 || saved.Text.Length == 0) return;

        UpdateSystemPrompts(preferences =>
        {
            var index = preferences.Prompts.FindIndex(existing => existing.Id == saved.Id);
            if (index >= 0) preferences.Prompts[index] = saved;
            else preferences.Prompts.Add(saved);
            preferences.ActiveId = saved.Id;
        });
    }

    public void DeleteSystemPrompt(Guid id) => UpdateSystemPrompts(preferences =>
    {
        preferences.Prompts.RemoveAll(prompt => prompt.Id == id);
        if (preferences.ActiveId == id) preferences.ActiveId = null;
    });

    private void UpdateSystemPrompts(Action<SystemPromptPreferences> change)
    {
        var old = ActiveSystemPrompt?.Text;
        _settings.Update(settings => change(settings.SystemPrompts));
        if (SelectedTemplate.Instruction is null && old != ActiveSystemPrompt?.Text) ForgetTranscript();
        Raise(nameof(SystemPrompts));
        Raise(nameof(ActiveSystemPrompt));
    }

    public void ToggleStealth()
    {
        if (!CanToggleStealth) return;
        ForgetTranscript();
        IsStealthEnabled = !IsStealthEnabled;
        _settings.Update(settings => settings.StealthMode = IsStealthEnabled);
        CancelErrorReset();
        StealthStatus = null;
    }

    public async Task LoadApiKeyIfNeededAsync()
    {
        if (_didLoadKey || IsUpdatingKey) return;
        await UpdateApiKeyAsync(Connection.Keys.Load);
    }

    public async Task SaveApiKeyAsync()
    {
        var key = TrimmedDraftKey;
        if (!CanSaveKey) return;
        await UpdateApiKeyAsync(() =>
        {
            Connection.Keys.Save(key);
            return key;
        });
    }

    private async Task UpdateApiKeyAsync(Func<string> operation)
    {
        IsUpdatingKey = true;
        KeyStoreError = null;
        try
        {
            var key = await Task.Run(operation);
            ApiKey = key;
            DraftApiKey = key;
            _didLoadKey = true;
        }
        catch (Exception error)
        {
            KeyStoreError = error.Message;
        }
        finally
        {
            IsUpdatingKey = false;
        }
    }

    /// <summary>Captures the screen or a region. Returns whether to present the workspace afterwards.</summary>
    public async Task<bool> CaptureAsync(bool selectRegion)
    {
        if (Activity is not null) return false;
        ForgetTranscript();
        var stealth = IsStealthEnabled;
        if (stealth)
        {
            CancelErrorReset();
            StealthStatus = selectRegion ? Core.StealthStatus.Waiting : Core.StealthStatus.Sending;
        }
        Activity = selectRegion ? CaptureActivity.Selecting : CaptureActivity.Capturing;

        try
        {
            CaptureRegion? region = null;
            if (selectRegion)
            {
                // Stealth Mode always selects without dimming, a frame or a hint, whatever the provider.
                var selection = await _regionPicker.SelectAsync(stealth, dragging =>
                {
                    if (stealth) StealthStatus = dragging ? Core.StealthStatus.Dragging : Core.StealthStatus.Waiting;
                });
                if (selection is null)
                {
                    if (stealth) StealthStatus = null;
                    return false;
                }
                region = selection;
                Activity = CaptureActivity.Capturing;
            }

            if (stealth) StealthStatus = Core.StealthStatus.Sending;
            ErrorMessage = null;
            var image = await _screenCapture.TakeScreenshotAsync(region);
            Screenshot = image;
            Answer = null;

            if (stealth)
            {
                await LoadApiKeyIfNeededAsync();
                if (HasKey) await RequestAnswerAsync(image);
                else ErrorMessage = KeyStoreError ?? $"Сохраните ключ {Provider} в настройках Capt.";
            }
        }
        catch (Exception error)
        {
            Screenshot = null;
            Answer = null;
            ErrorMessage = $"Не удалось сделать снимок. {error.Message}";
        }
        finally
        {
            Activity = null;
        }

        if (stealth) FinishStealthRequest();
        return !stealth;
    }

    private void FinishStealthRequest()
    {
        if (ErrorMessage is null)
            StealthStatus = Answer is null ? null : Core.StealthStatus.Ready;
        else
        {
            StealthStatus = Core.StealthStatus.Failed;
            ScheduleErrorReset();
        }
    }

    public async Task SendAsync()
    {
        if (!CanSend || Screenshot is not { } screenshot) return;
        ForgetTranscript();
        ErrorMessage = null;
        try
        {
            await RequestAnswerAsync(screenshot);
        }
        finally
        {
            Activity = null;
        }
    }

    public IReadOnlyList<TranscriptTemplate> TranscriptTemplates => TranscriptTemplate.All;

    public TranscriptTemplate SelectedTemplate
    {
        get => TranscriptTemplates.FirstOrDefault(t => t.Id == _settings.Current.TranscriptTemplateId)
               ?? TranscriptTemplates[0];
        set
        {
            if (value is null || value == SelectedTemplate || !TranscriptTemplates.Contains(value) || !IsIdle) return;
            _settings.Update(settings => settings.TranscriptTemplateId = value.Id);
            ForgetTranscript();
            Raise();
        }
    }

    public TranscriptTarget ManualTarget => TranscriptTarget.Create(_settings.Current, Provider, SelectedTemplate);
    private string ModelId => string.IsNullOrWhiteSpace(Model) ? DefaultModel : Model.Trim();

    public Task SendTranscriptAsync(string transcript, RecordingEntry? recording = null)
    {
        if (!CaptAction.SendTranscript.IsEnabled(this)) return Task.CompletedTask;
        ForgetTranscript();
        if (string.IsNullOrWhiteSpace(transcript))
        {
            Answer = null;
            ErrorMessage = "Пока нет распознанных фраз.";
            return Task.CompletedTask;
        }
        return RunTranscriptAsync(new TranscriptAnalysis(transcript, ManualTarget, recording, fromProfile: false));
    }

    public Task SendProfileTranscriptAsync(string transcript, RecordingEntry recording, TranscriptTarget target)
    {
        if (!IsIdle || IsUpdatingKey || string.IsNullOrWhiteSpace(transcript) || !Enum.IsDefined(target.Provider))
            return Task.CompletedTask;
        ForgetTranscript();
        return RunTranscriptAsync(new TranscriptAnalysis(transcript, target, recording, fromProfile: true));
    }

    public void RecordingRemoved(RecordingEntry recording)
    {
        if (_retryTranscript?.Recording?.Stem == recording.Stem ||
            SavedSummary?.StartsWith(recording.Stem + ".summary-", StringComparison.OrdinalIgnoreCase) == true)
        {
            ForgetTranscript();
            Answer = null;
            ErrorMessage = null;
        }
    }

    public Task RetryTranscriptAsync() =>
        CanRetryTranscript && _retryTranscript is { } retry ? RunTranscriptAsync(retry) : Task.CompletedTask;

    public void CancelTranscript()
    {
        if (!CanCancelTranscript) return;
        _transcriptCancellation!.Cancel();
        if (_transcriptCancellation is not null) ReportTranscript("Отменяю запрос…");
    }

    private void ReportTranscript(string message)
    {
        _transcriptProgress = message;
        RaiseResult();
    }

    private void ForgetTranscript()
    {
        SavedSummary = null;
        SummaryError = null;
        _retryTranscript = null;
        _transcriptCancelled = false;
        RaiseResult();
    }

    private async Task RunTranscriptAsync(TranscriptAnalysis job)
    {
        using var cancellation = new CancellationTokenSource();
        _transcriptCancellation = cancellation;
        _retryTranscript = null;
        _transcriptCancelled = false;
        var provider = job.Target.Provider;
        var connection = ConnectionFor(provider);
        _transcriptProgress = $"Ожидаем ответ {provider}…";
        if (IsStealthEnabled)
        {
            CancelErrorReset();
            StealthStatus = Core.StealthStatus.Sending;
        }
        Activity = CaptureActivity.Sending;
        Answer = null;
        ErrorMessage = null;
        try
        {
            string key;
            if (provider == Provider)
            {
                await LoadApiKeyIfNeededAsync();
                key = ApiKey;
            }
            else
            {
                // Using a different profile must not replace the screenshot key or the edit box in Settings.
                key = await Task.Run(connection.Keys.Load, cancellation.Token);
            }
            cancellation.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(key))
                throw new ProviderException((provider == Provider ? KeyStoreError : null) ??
                    $"Сохраните ключ {provider} в настройках Capt.");
            var answer = await job.RunAsync(connection.Client, key, ReportTranscript, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            Answer = answer;
            if (job.Recording is { } recording)
            {
                _transcriptCancellation = null;
                ReportTranscript("Сохраняю конспект…");
                try { SavedSummary = await recording.SaveSummaryAsync(answer); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // A storage error must not trigger another paid request or hide a valid answer.
                    SummaryError = "Не удалось сохранить Markdown. " + error.Message;
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            _transcriptCancelled = true;
        }
        catch (Exception error)
        {
            ErrorMessage = error.Message;
        }
        finally
        {
            if (Answer is null && (job.FromProfile || job.Target == ManualTarget))
                _retryTranscript = job;
            _transcriptProgress = null;
            _transcriptCancellation = null;
            Activity = null;
            if (IsStealthEnabled) FinishStealthRequest();
        }
    }

    private Task RequestAnswerAsync(Screenshot screenshot) =>
        RequestAnswerAsync(model => Connection.Client.AnalyzeAsync(screenshot.Jpeg, Prompt, ActiveSystemPrompt?.Text, model, ApiKey));

    private async Task RequestAnswerAsync(Func<string, Task<string>> request)
    {
        Activity = CaptureActivity.Sending;
        Answer = null;
        ErrorMessage = null;
        try
        {
            Answer = await request(ModelId);
        }
        catch (Exception error)
        {
            ErrorMessage = error.Message;
        }
    }

    private void ScheduleErrorReset()
    {
        var reset = new CancellationTokenSource();
        _errorReset = reset;
        _ = ResetAfterDelayAsync(reset.Token);
    }

    private async Task ResetAfterDelayAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(_failedStatusDuration, token);
        }
        catch (TaskCanceledException)
        {
            return;
        }
        if (!token.IsCancellationRequested) StealthStatus = null;
    }

    private void CancelErrorReset()
    {
        _errorReset?.Cancel();
        _errorReset?.Dispose();
        _errorReset = null;
    }

    private void RaiseKeyState()
    {
        Raise(nameof(HasKey));
        Raise(nameof(TrimmedDraftKey));
        Raise(nameof(CanSaveKey));
        Raise(nameof(CanSend));
        Raise(nameof(CanRetryTranscript));
    }
}
