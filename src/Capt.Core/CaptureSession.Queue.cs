namespace Capt.Core;

// Session mutations and continuations run on the UI thread. Only the provider is serialized.
public sealed partial class CaptureSession
{
    private sealed record PendingAnalysis(AnalysisRequest Job, Action? Starting, Guid? CopyProfile, string? FallbackModel)
    {
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public const int MaxWaiting = 8;
    private readonly Queue<PendingAnalysis> _waiting = new();
    private AnalysisRequest? _active;
    private string? _lastFinalStem;
    private bool _draining;
    private bool _stopping;
    private string? _queueNotice;

    // The regular answer view would otherwise immediately overwrite each completed response.
    // Keep only text from the current batch, with no image data or credentials.
    private sealed record Outcome(string[] Recordings, string Body);
    private readonly List<Outcome> _batch = [];

    private string? BatchText => !IsStealthEnabled && _batch.Count > 0
        ? string.Join("\n\n", _batch.Select(item => item.Body)) : null;

    private void RememberOutcome(AnalysisRequest job)
    {
        if (IsStealthEnabled || (_batch.Count == 0 && !HasWaiting)) return;
        var source = SourceTitle(job.Source);
        var text = ErrorMessage ?? (Answer is { } answer ? PlainAnswer.From(answer) : "Запрос отменён");
        if (_batch.Count == MaxWaiting + 1) _batch.RemoveAt(0);
        _batch.Add(new(Recordings(job.Source).Select(r => r.Stem).ToArray(), $"{source} · {job.Provider}\n{text}"));
    }

    // A profile selected after enqueue must never opt a pending answer into clipboard export.
    public Guid? ActiveCopyProfile { get; private set; }
    public int WaitingCount => _waiting.Count;
    public SpeechInterval? ActiveSpeechInterval => (_active as BufferAnalysis)?.Fragment?.Interval;
    public string? ActiveBufferLabel => _active is BufferAnalysis job
        ? $"Снимки {job.Images.Count} · Тексты {job.TextCount}"
        : null;
    public bool HasWaiting => WaitingCount != 0;
    public string? WaitingLabel => HasWaiting ? $"В очереди на анализ: {WaitingCount}" : null;
    public string? QueueNotice { get => _queueNotice; private set => Set(ref _queueNotice, value); }
    public bool CanCapture => !_stopping && _captureActivity is null &&
        (AutoSendScreenshots ? WaitingCount < MaxWaiting : !ScreenshotBufferFull);
    public bool CanQueueText => !_stopping && !IsSelecting && WaitingCount < MaxWaiting;

    private bool ImageSubmitted(Screenshot image) =>
        _active?.Source is AnalysisSource.Screen current && current.Image == image ||
        _waiting.Any(item => item.Job.Source is AnalysisSource.Screen screen && screen.Image == image);

    private static string SourceTitle(AnalysisSource source) => source switch
    {
        AnalysisSource.Screen => "Снимок",
        AnalysisSource.Attachments => "Вложения",
        AnalysisSource.Question => "Вопрос",
        _ => "Расшифровка"
    };

    private static IReadOnlyList<RecordingEntry> Recordings(AnalysisSource? source) => source switch
    {
        AnalysisSource.Transcript { Recording: { } single } => [single],
        AnalysisSource.Attachments group => group.Recordings,
        _ => []
    };

    private static bool UsesRecording(AnalysisSource? source, RecordingEntry entry) =>
        Recordings(source).Any(r => string.Equals(r.Stem, entry.Stem, StringComparison.OrdinalIgnoreCase));

    private static bool IncludesFinal(AnalysisRequest? job, RecordingEntry entry) => job switch
    {
        BufferAnalysis buffer => buffer.IncludesFinal(entry),
        TranscriptAnalysis { AfterStop: true } => UsesRecording(job.Source, entry),
        _ => false
    };

    public bool CanRemoveRecording(RecordingEntry entry) => !IsSelecting && !UsesRecording(_active?.Source, entry);

    // The shortcut sends a recording's final text once. History still allows explicit reanalysis.
    public bool HasFinalAnalysis(RecordingEntry entry) =>
        string.Equals(_lastFinalStem, entry.Stem, StringComparison.OrdinalIgnoreCase) ||
        IncludesFinal(_active, entry) || _waiting.Any(item => IncludesFinal(item.Job, entry));

    private void RaiseActivity()
    {
        Raise(nameof(Activity));
        Raise(nameof(IsIdle));
        Raise(nameof(IsSelecting));
        Raise(nameof(IsCapturing));
        Raise(nameof(IsSending));
        Raise(nameof(CanSend));
        Raise(nameof(HasAttachments));
        Raise(nameof(CanDiscardScreenshot));
        Raise(nameof(CanBrowseScreenshots));
        Raise(nameof(CanCapture));
        Raise(nameof(CanQueueText));
        Raise(nameof(CanChangeProvider));
        Raise(nameof(CanToggleStealth));
        Raise(nameof(WaitingCount));
        Raise(nameof(ActiveSpeechInterval));
        Raise(nameof(ActiveBufferLabel));
        Raise(nameof(HasWaiting));
        Raise(nameof(WaitingLabel));
        RaiseResult();
    }

    private Task EnqueueAnalysis(AnalysisRequest job, Action? starting = null, string? fallbackModel = null)
    {
        if (_stopping) return Task.CompletedTask;
        if (job is TranscriptAnalysis text &&
            ((_active is TranscriptAnalysis current && current.SameRequest(text)) ||
             _waiting.Any(item => item.Job is TranscriptAnalysis pending && pending.SameRequest(text))))
            return Task.CompletedTask;
        if (_waiting.Count >= MaxWaiting)
        {
            QueueNotice = job is ScreenshotAnalysis
                ? "Очередь заполнена. Снимок не отправлен."
                : "Очередь заполнена. Текст не отправлен. Его можно отправить из истории.";
            return Task.CompletedTask;
        }
        if (_active is null && !HasWaiting)
        {
            _batch.Clear();
            QueueNotice = null;
            // The new send already froze its own inputs, so restored attachments wait for a later one.
            if (job is not BufferAnalysis { Pending: not null }) ReleaseRetry(keep: job);
        }
        var profile = _settings.Current.ActiveProfile;
        // A saved recording is analyzed on its own. A retry stays in the dialog it was created for.
        if (job.ContextScope is null && job is not TranscriptAnalysis) job.Memory = CurrentMemory;
        job.ContextScope ??= _contextScope;
        var item = new PendingAnalysis(job, starting, IsStealthEnabled && profile.CopyAnswers ? profile.Id : null, fallbackModel);
        _waiting.Enqueue(item);
        if (_draining || IsUpdatingKey || _captureActivity is not null) RaiseActivity();
        else StartWaiting();
        return item.Completion.Task;
    }

    public void CancelWaiting() => RemoveWaiting(null);

    private void RemoveWaiting(RecordingEntry? entry)
    {
        if (!HasWaiting) return;
        var count = _waiting.Count;
        for (var i = 0; i < count; i++)
        {
            var item = _waiting.Dequeue();
            if (entry is not null && !UsesRecording(item.Job.Source, entry)) _waiting.Enqueue(item);
            else
            {
                if (item.Job is BufferAnalysis buffer) RestoreAttachments(buffer, entry);
                item.Completion.TrySetResult();
            }
        }
        RaiseActivity();
    }

    public void StopAnalysis()
    {
        _stopping = true;
        ResetFollowUp();
        ForgetDialog();
        CancelWaiting();
        CancelAnalysis();
    }

    private void StartWaiting()
    {
        if (!_draining && HasWaiting && !IsUpdatingKey && _captureActivity is null && !_stopping)
            _ = DrainAsync();
    }

    // Reserve the queue position at keypress. Do not fetch a key or call the provider for silence.
    private async Task<bool> WaitForMarkAsync(BufferAnalysis job)
    {
        using var cancellation = new CancellationTokenSource();
        _analysisCancellation = cancellation;
        _analysisProgress = job.Recent ? "Распознаю последнюю фразу…" : "Распознаю речь до метки…";
        RaiseActivity();
        try
        {
            var ready = await job.ResolveMarkAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (ready)
            {
                if (_batch.Count == 0) ReleaseRetry(keep: job);
                return true;
            }
            QueueNotice = job.Recent ? "В последних минутах записи нет речи." : "До метки нет новых фраз.";
        }
        catch (OperationCanceledException)
        {
            QueueNotice = "Отправка фрагмента отменена.";
        }
        catch (Exception error)
        {
            QueueNotice = "Фрагмент не отправлен. " + error.GetBaseException().Message;
        }
        finally
        {
            _analysisCancellation = null;
            _analysisProgress = null;
        }
        RestoreAttachments(job);
        return false;
    }

    private async Task DrainAsync()
    {
        _draining = true;
        try
        {
            while (!_stopping && !IsUpdatingKey && _captureActivity is null && _waiting.TryDequeue(out var item))
            {
                _active = item.Job;
                ActiveCopyProfile = item.CopyProfile;
                try
                {
                    if (item.Job is BufferAnalysis { Pending: not null } marked &&
                        !await WaitForMarkAsync(marked)) continue;
                    await RunAnalysisAsync(item.Job, item.Starting, item.FallbackModel);
                }
                catch (Exception error)
                {
                    // Provider failures are handled by RunAnalysisAsync. Surface unexpected presentation errors.
                    item.Completion.TrySetException(error);
                }
                finally
                {
                    _active = null;
                    ActiveCopyProfile = null;
                    RaiseActivity();
                    item.Completion.TrySetResult();
                }
            }
        }
        finally { _draining = false; }
    }
}
