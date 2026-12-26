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
public sealed partial class CaptureSession : ObservableObject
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
    private AnalysisResult? _result;
    private CaptureActivity? _captureActivity;
    private string? _errorMessage;
    private bool _isStealthEnabled;
    private StealthStatus? _stealthStatus;
    private bool _didLoadKey;
    private CancellationTokenSource? _errorReset;
    private CancellationTokenSource? _analysisCancellation;
    private AnalysisRequest? _retry;
    private string? _analysisProgress;
    private bool _analysisCancelled;
    private string? _savedSummary;
    private AnswerStream? _stream;
    private string? _streamText;
    private string? _summaryError;
    public string? SavedSummary { get => _savedSummary; private set => Set(ref _savedSummary, value); }
    public string? SummaryError { get => _summaryError; private set => Set(ref _summaryError, value); }

    public CaptureSession(ISettingsStore settings, ProviderConnection openRouter, ProviderConnection gemini,
                          IScreenCapture screenCapture, IRegionPicker regionPicker,
                          TimeSpan? failedStatusDuration = null)
    {
        _settings = settings;
        _previewProfile = settings.Current.ActiveProfileId;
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
    public string DefaultModel => AnalysisRequest.DefaultModel(Provider);

    public bool AllowTranscriptSplitting
    {
        get => _settings.Current.AllowTranscriptSplitting;
        set
        {
            if (value == AllowTranscriptSplitting) return;
            _settings.Update(settings => settings.AllowTranscriptSplitting = value);
            Raise();
        }
    }

    /// <summary>Applies to requests created afterwards. A retry keeps the length of its request.</summary>
    public AnswerLength AnswerLength
    {
        get => Enum.IsDefined(_settings.Current.AnswerLength) ? _settings.Current.AnswerLength : AnswerLength.Normal;
        set
        {
            if (!Enum.IsDefined(value) || value == AnswerLength) return;
            _settings.Update(settings => settings.AnswerLength = value);
            Raise();
        }
    }

    public bool CanChangeProvider => IsIdle && !IsUpdatingKey && !IsStealthEnabled;

    public async Task SelectProviderAsync(ApiProvider provider)
    {
        if (!Enum.IsDefined(provider)) throw new ArgumentOutOfRangeException(nameof(provider));
        if (Provider == provider || !CanChangeProvider) return;
        ResetFollowUp();
        ForgetDialog();
        // A profile request keeps its own provider even when the user edits screenshot settings.
        if (_retry is not TranscriptAnalysis { FromProfile: true })
        {
            if (Result?.Source is AnalysisSource.Transcript) ForgetRetry();
            else ResetAnalysis();
        }
        ApiKey = "";
        DraftApiKey = "";
        _didLoadKey = false;
        KeyStoreError = null;
        Provider = provider;
        _settings.Update(settings => settings.Provider = provider);
        Raise(nameof(Provider));
        Raise(nameof(ScreenshotHint));
        Raise(nameof(SelectionHint));
        Raise(nameof(DefaultModel));
        Raise(nameof(FallbackModel));
        Raise(nameof(FallbackHint));
        Raise(nameof(Model));
        await LoadApiKeyIfNeededAsync();
    }

    public string Model
    {
        get => (Provider == ApiProvider.Gemini ? _settings.Current.GeminiModel : _settings.Current.OpenRouterModel) ?? DefaultModel;
        set
        {
            if (value == Model) return;
            DiscardManualRetry();
            _settings.Update(settings =>
            {
                if (Provider == ApiProvider.Gemini) settings.GeminiModel = value;
                else settings.OpenRouterModel = value;
            });
            Raise(nameof(Model));
            Raise(nameof(FallbackHint));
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
            Raise(nameof(CanDiscardScreenshot));
            Raise(nameof(CanBrowseScreenshots));
            Raise(nameof(ScreenshotPosition));
            Raise(nameof(ResultStatus));
        }
    }

    public string? Answer => Result?.Text;

    public AnalysisResult? Result
    {
        get => _result;
        private set
        {
            if (!Set(ref _result, value)) return;
            Raise(nameof(Answer));
            RaiseResult();
        }
    }

    public CaptureActivity? Activity => _captureActivity ?? (IsSending ? CaptureActivity.Sending : null);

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
        CaptureActivity.Sending => _analysisProgress ?? "Отправка…",
        _ when !IsStealthEnabled && _batch.Count > 1 => $"Обработано запросов: {_batch.Count}",
        _ when _analysisCancelled => "Запрос отменён",
        _ when ErrorMessage is not null => "Ошибка",
        _ when Result is { End: AnswerEnd.Truncated } => "Ответ обрезан по длине",
        _ when Result is { End: AnswerEnd.Stopped } => "Ответ остановлен",
        _ when Result is { End: AnswerEnd.Interrupted } => "Ответ неполный",
        _ when Answer is not null && SavedSummary is not null => "Конспект сохранён в истории",
        _ when Result?.Source is AnalysisSource.Screen shot && shot.Image != Screenshot => "Ответ по предыдущему снимку",
        _ when Result?.FirstChunk is { } first => $"Ответ готов · начало через {first.TotalSeconds:0.0} с",
        _ when Answer is not null => "Ответ готов",
        _ when Screenshot is not null => "Снимок готов к отправке",
        _ => "Ожидание снимка"
    };

    /// <summary>The displayed text is one whole answer, not an error, a cancelled request or a partial stream.</summary>
    public bool IsAnswerComplete => IsIdle && !_analysisCancelled && ErrorMessage is null &&
        (IsStealthEnabled || _batch.Count <= 1) && Result is { End: AnswerEnd.Complete };

    /// <summary>What the answer views show. <see cref="Answer"/> keeps the original with its Markdown and LaTeX.</summary>
    public string ResultText => !IsIdle ? PlainAnswer.From(_streamText ?? "", growing: true)
        : BatchText ?? ErrorMessage ?? PlainAnswer.From(Answer ?? "");

    /// <summary>Text the provider has sent so far for the active request, or null before the first part.</summary>
    public string? StreamingAnswer => _streamText;
    /// <summary>What the active request is about, for the label of its streamed answer.</summary>
    public AnalysisSource? ActiveSource => _active?.Source;
    public string CancelAnalysisLabel => _streamText is null ? "Отменить запрос" : "Остановить ответ";

    private void RaiseResult()
    {
        Raise(nameof(ResultStatus));
        Raise(nameof(IsAnswerComplete));
        Raise(nameof(ResultText));
        Raise(nameof(CanCancelAnalysis));
        Raise(nameof(CancelAnalysisLabel));
        Raise(nameof(CanRetryAnalysis));
        Raise(nameof(CanRetryWithFallback));
        Raise(nameof(CanFollowUp));
        Raise(nameof(AnalysisProgress));
        Raise(nameof(RetryLabel));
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
    public bool CanSend => Screenshot is { } image && (HasKey || (IsStealthEnabled && !_didLoadKey)) &&
                           (!IsStealthEnabled || Buffer.Screenshots.Contains(image)) && !IsUpdatingKey && _captureActivity is null &&
                           !_stopping && WaitingCount < MaxWaiting && !ImageSubmitted(image);
    public bool CanToggleStealth => IsIdle && !IsUpdatingKey;
    public bool IsIdle => Activity is null && !HasWaiting;
    public bool IsSelecting => Activity == CaptureActivity.Selecting;
    public bool IsCapturing => Activity == CaptureActivity.Capturing;
    public bool IsSending => _active is not null;
    public bool CanCancelAnalysis => _analysisCancellation is { IsCancellationRequested: false };
    public bool CanRetryAnalysis => !_stopping && _retry is not null && IsIdle && !IsUpdatingKey;
    public string? AnalysisProgress => _analysisProgress;
    public string? RetryLabel => _retry switch
    {
        ScreenshotAnalysis image => $"Повторить анализ снимка · {image.Provider}",
        BufferAnalysis { Asked: true, Source: AnalysisSource.Question } question => $"Повторить вопрос · {question.Provider}",
        BufferAnalysis buffer => $"Повторить {(buffer.Asked ? "вопрос" : "запрос")} · снимки {buffer.Images.Count} · тексты " +
            $"{buffer.TextCount} · {buffer.Provider}",
        TranscriptAnalysis text => $"Повторить анализ текста · {text.Provider}",
        FollowUpAnalysis turn => $"Повторить уточнение · {turn.Provider}",
        _ => null
    };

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
        if (SelectedTemplate.Instruction is null && old != ActiveSystemPrompt?.Text) DiscardManualRetry();
        Raise(nameof(SystemPrompts));
        Raise(nameof(ActiveSystemPrompt));
    }

    public void ToggleStealth()
    {
        if (!CanToggleStealth) return;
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
            StartWaiting();
        }
    }

    /// <summary>The area of the last screenshot of a region. Kept until Capt quits.</summary>
    public CaptureRegion? LastRegion { get; private set; }
    public bool CanRepeatRegion => LastRegion is not null && CanCapture;

    /// <summary>Captures the last region again without a selection.</summary>
    public Task<bool> RepeatRegionAsync() =>
        CanRepeatRegion ? CaptureAsync(selectRegion: false, LastRegion) : Task.FromResult(false);

    /// <summary>Captures the screen or a region. Returns whether to present the workspace afterwards.</summary>
    public Task<bool> CaptureAsync(bool selectRegion) => CaptureAsync(selectRegion, null);

    private async Task<bool> CaptureAsync(bool selectRegion, CaptureRegion? region)
    {
        if (!CanCapture) return false;
        var stealth = IsStealthEnabled;
        var profile = _settings.Current.ActiveProfile;
        var autoSend = profile.AutoSendScreenshots;
        var concurrent = IsSending || HasWaiting;
        _captureActivity = selectRegion ? CaptureActivity.Selecting : CaptureActivity.Capturing;
        if (stealth && !concurrent)
        {
            CancelErrorReset();
            StealthStatus = selectRegion || !autoSend ? Core.StealthStatus.Waiting : Core.StealthStatus.Sending;
        }
        RaiseActivity();

        Task? send = null;
        try
        {
            if (selectRegion)
            {
                region = await _regionPicker.SelectAsync(stealth, dragging =>
                {
                    if (stealth && !concurrent)
                        StealthStatus = dragging ? Core.StealthStatus.Dragging : Core.StealthStatus.Waiting;
                });
                if (region is null || _stopping)
                {
                    if (stealth && !concurrent) StealthStatus = null;
                    return false;
                }
                _captureActivity = CaptureActivity.Capturing;
                RaiseActivity();
            }

            if (stealth && !concurrent && autoSend) StealthStatus = Core.StealthStatus.Sending;
            var image = await _screenCapture.TakeScreenshotAsync(region);
            if (_stopping) return false;
            if (region is not null) LastRegion = region;
            if (profile != _settings.Current.ActiveProfile)
            {
                QueueNotice = "Профиль сменился во время захвата. Сделайте снимок ещё раз.";
                if (stealth && !concurrent) StealthStatus = null;
                return false;
            }
            // A capture can outlive a change of consent or a reduction of the limit.
            var submit = autoSend && profile.AutoSendScreenshots;
            if (!submit && ScreenshotBufferFull)
            {
                QueueNotice = "Буфер заполнен. Новый снимок не сохранён и не отправлен.";
                if (stealth && !concurrent) StealthStatus = null;
                return false;
            }
            Screenshot = image;
            if (submit) send = SendScreenshotAsync(image);
            else
            {
                if (!concurrent)
                {
                    ResetAnalysis(keepRetry: _retry is BufferAnalysis or FollowUpAnalysis);
                    if (stealth) StealthStatus = null;
                }
                Buffer.Add(image);
                RaiseBuffer();
            }
        }
        catch (Exception error)
        {
            var message = $"Не удалось сделать снимок. {error.Message}";
            if (concurrent) QueueNotice = message;
            else
            {
                Screenshot = Buffer.Screenshots.LastOrDefault();
                ResetAnalysis(keepRetry: _retry is BufferAnalysis or FollowUpAnalysis);
                ErrorMessage = message;
                if (stealth) FinishStealthRequest();
            }
        }
        finally
        {
            _captureActivity = null;
            StartWaiting();
            RaiseActivity();
        }
        if (send is not null) await send;
        return !stealth && !_stopping;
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

    public Task SendAsync() => CanSend && Screenshot is { } image
        ? SendScreenshotAsync(image) : Task.CompletedTask;

    private Task SendScreenshotAsync(Screenshot image) =>
        EnqueueAnalysis(new ScreenshotAnalysis(image, Provider, AnalysisRequest.ResolveModel(_settings.Current, Provider),
                                                 Prompt, ActiveSystemPrompt?.Text, AnswerLength));

    public IReadOnlyList<TranscriptTemplate> TranscriptTemplates => TranscriptTemplate.All;

    public TranscriptTemplate SelectedTemplate
    {
        get => TranscriptTemplates.FirstOrDefault(t => t.Id == _settings.Current.TranscriptTemplateId)
               ?? TranscriptTemplates[0];
        set
        {
            if (value is null || value == SelectedTemplate || !TranscriptTemplates.Contains(value) || !IsIdle) return;
            _settings.Update(settings => settings.TranscriptTemplateId = value.Id);
            DiscardManualRetry();
            Raise();
        }
    }

    public TranscriptTarget ManualTarget => TranscriptTarget.Create(_settings.Current, Provider, SelectedTemplate);

    public Task SendTranscriptAsync(string transcript, RecordingEntry? recording = null)
    {
        if (!CaptAction.SendTranscript.IsEnabled(this)) return Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(transcript))
        {
            if (IsIdle)
            {
                ResetAnalysis(keepRetry: _retry is BufferAnalysis or FollowUpAnalysis);
                ErrorMessage = "Пока нет распознанных фраз.";
            }
            return Task.CompletedTask;
        }
        return EnqueueAnalysis(new TranscriptAnalysis(transcript, ManualTarget, recording, fromProfile: false));
    }

    public Task SendProfileTranscriptAsync(string transcript, RecordingEntry recording, TranscriptTarget target) =>
        QueueTranscript(transcript, recording, target, fromProfile: true, afterStop: false);

    public Task SendFinalTranscriptAsync(string transcript, RecordingEntry recording, TranscriptTarget target,
                                         Action onStarting, bool fromProfile = true) =>
        HasFinalAnalysis(recording) ? Task.CompletedTask :
            QueueTranscript(transcript, recording, target, fromProfile, afterStop: true, onStarting);

    private Task QueueTranscript(string transcript, RecordingEntry recording, TranscriptTarget target,
                                 bool fromProfile, bool afterStop, Action? starting = null)
    {
        if (string.IsNullOrWhiteSpace(transcript) || !Enum.IsDefined(target.Provider))
            return Task.CompletedTask;
        var job = new TranscriptAnalysis(transcript, target, recording, fromProfile, afterStop);
        return EnqueueAnalysis(job, starting);
    }

    public void RecordingRemoved(RecordingEntry recording)
    {
        if (UsesRecording(_context?.Source, recording)) ResetFollowUp();
        if (_memory.Any(IsAbout) || UsesRecording(_retry?.Source, recording)) ForgetTurns(IsAbout);
        bool IsAbout(Remembered item) => item.Recordings.Any(r => string.Equals(r.Stem, recording.Stem, StringComparison.OrdinalIgnoreCase));
        RemoveBufferedTranscript(recording);
        if (string.Equals(_lastFinalStem, recording.Stem, StringComparison.OrdinalIgnoreCase)) _lastFinalStem = null;
        RemoveWaiting(recording);
        if (_batch.RemoveAll(item => item.Recordings.Contains(recording.Stem)) > 0) RaiseResult();
        if (UsesRecording(_retry?.Source, recording))
        {
            var failed = _retry as BufferAnalysis;
            ForgetRetry();
            // Screenshots and other recordings of a failed manual send stay available.
            if (failed is not null && RestoreAttachments(failed, recording)) QueueNotice = RestoredNotice;
        }
        if (UsesRecording(Result?.Source, recording))
            ResetAnalysis(keepRetry: true);
    }

    public Task RetryAnalysisAsync() =>
        CanRetryAnalysis && _retry is { } retry ? EnqueueAnalysis(retry) : Task.CompletedTask;

    public void CancelAnalysis()
    {
        if (_analysisCancellation is not { IsCancellationRequested: false } cancellation) return;
        cancellation.Cancel();
        if (_analysisCancellation == cancellation) ReportAnalysis("Отменяю запрос…");
    }

    private void ReportAnalysis(string message)
    {
        _analysisProgress = message;
        RaiseResult();
    }

    private void DiscardManualRetry()
    {
        if (_retry is TranscriptAnalysis { FromProfile: false }) ForgetRetry();
    }

    private const string RestoredNotice = "Вложения неудачного запроса возвращены в буфер.";

    /// <summary>A failed manual send owns its attachments. Dropping its retry returns them to the profile buffer.</summary>
    private void ReleaseRetry(AnalysisRequest? keep = null)
    {
        var failed = _retry as BufferAnalysis;
        _retry = null;
        if (failed is not null && !ReferenceEquals(failed, keep) && RestoreAttachments(failed))
            QueueNotice = RestoredNotice;
    }

    private void ForgetRetry()
    {
        _retry = null;
        QueueNotice = null;
        if (IsIdle && Result is null) ResetAnalysis();
        else RaiseResult();
    }

    private void ResetAnalysis(bool keepRetry = false)
    {
        if (!keepRetry)
        {
            _batch.Clear();
            QueueNotice = null;
            ReleaseRetry();
        }
        _analysisCancelled = false;
        SavedSummary = null;
        SummaryError = null;
        Result = null;
        ErrorMessage = null;
        RaiseResult();
    }

    private async Task RunAnalysisAsync(AnalysisRequest job, Action? starting, string? fallbackModel)
    {
        var rejected = false;
        using var cancellation = new CancellationTokenSource();
        var provider = job.Provider;
        var model = fallbackModel ?? job.Model;
        var connection = ConnectionFor(provider);
        AnswerStream? stream = null;
        // The previous question may have been answered only now, while this one waited.
        job.History ??= job.Memory is { } memory && memory == CurrentMemory ? MemoryFor(provider) : [];
        _analysisCancellation = cancellation;
        _analysisProgress = fallbackModel is null ? $"Ожидаем ответ {provider}…" : $"Запасная модель · {provider}…";
        if (IsStealthEnabled)
        {
            CancelErrorReset();
            StealthStatus = Core.StealthStatus.Sending;
        }
        ResetAnalysis(keepRetry: true);
        RaiseActivity();
        try
        {
            starting?.Invoke();
            cancellation.Token.ThrowIfCancellationRequested();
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
            stream = OpenStream(provider);
            var answer = await job.RunAsync(connection.Client, key, model, ReportAnalysis, stream, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            _analysisCancellation = null;
            await AcceptAsync(job, model, answer, stream.Truncated ? AnswerEnd.Truncated : AnswerEnd.Complete, stream.FirstChunk);
        }
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
            // Stopping a streamed answer keeps what has arrived. Nothing else is sent.
            if (stream is { HasText: true }) await AcceptAsync(job, model, stream.Text, AnswerEnd.Stopped, stream.FirstChunk);
            else _analysisCancelled = true;
        }
        catch (RequestValidationException error)
        {
            // An unsupported fallback does not invalidate the original request or return its inputs twice.
            rejected = fallbackModel is null;
            ErrorMessage = error.Message;
            if (rejected && job is BufferAnalysis buffer && RestoreAttachments(buffer))
                ErrorMessage += " Вложения возвращены в буфер профиля.";
        }
        catch (Exception error)
        {
            if (stream is { HasText: true })
                await AcceptAsync(job, model, stream.Text, AnswerEnd.Interrupted, stream.FirstChunk, error.Message);
            else ErrorMessage = error.Message;
        }
        finally
        {
            CloseStream();
            RememberOutcome(job);
            // A partial answer keeps the request and its attachments for an explicit retry.
            var failed = Result is null or { IsPartial: true };
            if (!_stopping && !rejected && failed && (job is not FollowUpAnalysis || job.ContextScope == _contextScope)
                && (job is not TranscriptAnalysis { FromProfile: false } manual ||
                                   manual.Target == ManualTarget))
            {
                _retry = job;
                _fallbackAttempt = fallbackModel is not null || (stream is not null && !cancellation.IsCancellationRequested)
                    ? new object() : null;
            }
            if (HasWaiting && (failed || SummaryError is not null))
            {
                var source = SourceTitle(job.Source);
                var outcome = ErrorMessage ?? SummaryError ?? (Result is null ? "Запрос отменён" : "Ответ неполный");
                QueueNotice = $"{source} · {provider} · {outcome}";
            }
            _analysisProgress = null;
            _analysisCancellation = null;
            if (IsStealthEnabled) FinishStealthRequest();
        }
    }

    private async Task AcceptAsync(AnalysisRequest job, string model, string text, AnswerEnd end, TimeSpan? firstChunk,
                                   string? reason = null)
    {
        text = text.Trim();
        if (end is AnswerEnd.Complete or AnswerEnd.Truncated)
        {
            RememberAnswer(job, model, text);
            RememberTurn(job, text);
        }
        if (end != AnswerEnd.Complete) text += "\n\n" + AnalysisResult.Marker(end, reason);
        Result = new AnalysisResult(job.Source, job.Provider, model, text) { End = end, FirstChunk = firstChunk };
        // A refinement is a separate answer. Leave the saved summary and the live buffer untouched.
        if (job is FollowUpAnalysis) return;
        var recordings = Recordings(job.Source);
        if (!Result.IsPartial)
        {
            if (job.Source is AnalysisSource.Screen shot) RemoveBufferedScreenshot(shot.Image);
            foreach (var entry in recordings)
            {
                if (IncludesFinal(job, entry))
                {
                    _lastFinalStem = entry.Stem;
                    RemoveBufferedTranscript(entry, finalOnly: true);
                }
            }
        }
        // A combined answer belongs to the newest included recording. Save it only once.
        // A stopped answer stays in memory: the user cancelled the request.
        if (end != AnswerEnd.Stopped && recordings.LastOrDefault() is { } recording)
        {
            ReportAnalysis("Сохраняю конспект…");
            try { SavedSummary = await recording.SaveSummaryAsync(text); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A storage error must not trigger another paid request or hide a valid answer.
                SummaryError = "Не удалось сохранить Markdown. " + error.Message;
            }
        }
    }

    /// <summary>Parts arrive on a worker thread. Coalesce them into one UI update at a time.</summary>
    private AnswerStream OpenStream(ApiProvider provider)
    {
        var context = SynchronizationContext.Current;
        var posted = 0;
        AnswerStream? stream = null;
        stream = new AnswerStream(() =>
        {
            if (Interlocked.Exchange(ref posted, 1) == 1) return;
            if (context is null) Show();
            else context.Post(_ => Show(), null);
        });

        void Show()
        {
            Volatile.Write(ref posted, 0);
            if (!ReferenceEquals(_stream, stream)) return;
            var text = stream!.Text;
            if (text == _streamText) return;
            _streamText = text;
            _analysisProgress = $"Получаю ответ {provider}…";
            Raise(nameof(StreamingAnswer));
            RaiseResult();
        }

        _stream = stream;
        return stream;
    }

    private void CloseStream()
    {
        _stream = null;
        if (_streamText is null) return;
        _streamText = null;
        Raise(nameof(StreamingAnswer));
        RaiseResult();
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
        Raise(nameof(CanRetryAnalysis));
        Raise(nameof(CanRetryWithFallback));
        Raise(nameof(CanFollowUp));
    }
}
