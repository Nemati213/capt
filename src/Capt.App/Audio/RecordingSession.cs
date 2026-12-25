using System.IO;
using System.Text;
using System.Windows.Threading;
using Capt.Audio;
using Capt.Audio.Transcription;
using Capt.Core;

namespace Capt.App.Audio;

internal enum RecordingPhase { Idle, Starting, Recording, Draining, Refining, Skipping }

internal sealed record RecordingTranscript(RecordingEntry Entry, string Text, TranscriptTarget Target, bool FromProfile);

internal delegate Task<ISpeechRecording> StartRecording(AudioSource source, string language, string file,
    Action<TranscriptLine> onLine, Action<Exception> onError);

/// <summary>One session per application. Commands and notifications run on the UI dispatcher, even without a window.</summary>
internal sealed class RecordingSession
{
    private readonly DispatcherTimer _meter = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly AudioSources _sources = new();
    private readonly ISettingsStore _settings;
    private readonly Func<IReadOnlyList<AudioSource>> _listSources;
    private readonly StartRecording _start;
    private readonly string _musicFolder;
    private ISpeechRecording? _recording;
    private Task _transition = Task.CompletedTask;
    private CancellationTokenSource? _skipFinal;
    private bool _closing;
    private bool _explicitSource;
    private string? _recognitionError;
    private int _generation;
    private StringBuilder _text = new();

    public RecordingSession(StartRecording? start = null, string? musicFolder = null,
        ISettingsStore? settings = null, Func<IReadOnlyList<AudioSource>>? listSources = null)
    {
        _settings = settings ?? new MemorySettingsStore();
        _listSources = listSources ?? _sources.Refresh;
        _start = start ?? SpeechRecording.StartAsync;
        _musicFolder = musicFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
        _meter.Tick += (_, _) => Tick();
        LoadProfile();
    }

    public event Action? Changed;
    public event Action? RecordingFinished;
    public event Action<RecordingEntry>? RecordingRemoved;
    public event Action<RecordingTranscript>? AnalysisRequested;
    public event Action<BufferedTranscript>? TranscriptBuffered;
    public event Action? SourceRequired;
    // Null replaces the whole text. Ordinary live updates only append the new phrase.
    public event Action<string?>? TranscriptChanged;
    public RecordingPhase Phase { get; private set; }
    public string? StatusCode => Phase switch
    {
        RecordingPhase.Idle => null,
        RecordingPhase.Starting => "…",
        RecordingPhase.Recording => "Rec",
        _ => "Fin"
    };
    private string _status = "Выберите приложение для записи.";
    public string Status => IsFinishing && _afterStop is { } send
        ? $"{_status} После сохранения текст получит {send.Target.Provider}."
        : _status;
    public AudioSource? Source { get; private set; }
    public string? PreferredProcessName => _settings.Current.ActiveProfile.ProcessName;
    public IReadOnlyList<AudioSource> AvailableSources { get; private set; } = [];
    public string Language { get; private set; } = "ru";
    public RecordingEntry? CurrentRecording { get; private set; }
    private Guid _recordingProfile;
    public string? ActiveWav { get; private set; }
    public string CurrentTranscript => _text.ToString();
    private string? _remaining;
    public string RemainingTranscript => _remaining ?? CurrentTranscript;
    private SpeechInterval? _savedInterval;
    private bool _excludeFinal;

    // Excluding an attachment never removes its history entry or edits the saved transcript.
    public void ExcludeFinal(RecordingEntry entry)
    {
        if (CurrentRecording?.Stem != entry.Stem || AnalyzeAfterStop || Phase == RecordingPhase.Recording) return;
        _excludeFinal = true;
        Changed?.Invoke();
    }

    public bool CanExcludePending => !_closing && IsFinishing && !AnalyzeAfterStop && !_excludeFinal;

    public SpeechInterval? CurrentInterval => _recording is { } live
        ? new(live.LastBoundary, live.Recorded.TotalSeconds) : null;
    public SpeechFragment RemainingFragment => new(RemainingTranscript, _savedInterval);
    private TranscriptTarget? _recordingTarget;
    private (TranscriptTarget Target, bool FromProfile)? _afterStop;
    public bool AnalyzeAfterStop => _afterStop.HasValue;
    public bool IsFinishing => Phase is RecordingPhase.Draining or RecordingPhase.Refining;

    public TranscriptTarget? ProfileTarget => _recordingTarget ?? TranscriptTarget.FromProfile(_settings.Current);

    private TaskCompletionSource<SpeechFragment>? _manualFinal;

    public Task<SpeechFragment> RequestAfterStop(TranscriptTarget target, bool fromProfile)
    {
        if (_closing || !IsFinishing || AnalyzeAfterStop) throw new InvalidOperationException();
        _manualFinal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _afterStop = (target, fromProfile);
        Changed?.Invoke();
        return _manualFinal.Task;
    }

    public void KeepThisRecordingLocal()
    {
        if (!AnalyzeAfterStop) return;
        _manualFinal?.TrySetCanceled();
        _manualFinal = null;
        _afterStop = null;
        if (Phase == RecordingPhase.Recording) UpdateStatus();
        else Changed?.Invoke();
    }

    public bool HasTranscript => !_closing && Phase != RecordingPhase.Starting && _text.Length > 0;
    public async Task<SpeechFragment> MarkTranscriptAsync()
    {
        if (Phase != RecordingPhase.Recording || _recording is null || _closing) return new("");
        return Fragment(await _recording.MarkAsync());
    }

    private static SpeechFragment Fragment(TranscriptSlice slice) =>
        new(string.Concat(slice.Lines.Select(line => line + Environment.NewLine)), new(slice.Start, slice.End));

    /// <summary>Phrases of the last seconds. The mark does not move, so the next manual send still includes them.</summary>
    public async Task<SpeechFragment> RecentTranscriptAsync(int seconds) =>
        Phase != RecordingPhase.Recording || _recording is null || _closing ? new("") : Fragment(await _recording.RecentAsync(seconds));

    public Task<IReadOnlyList<TimedText>> TranscribeAsync(float[] samples16k, string language,
        IReadOnlyList<(double Start, double End)> speech, CancellationToken cancellation) =>
        (_recording ?? throw new InvalidOperationException("Запись уже остановлена."))
            .TranscribeAsync(samples16k, language, speech, cancellation);

    /// <summary>A spoken question needs a model that is neither being loaded nor busy with a final pass.</summary>
    public bool CanRecognizeVoice => !_closing && Phase is RecordingPhase.Idle or RecordingPhase.Recording;

    public bool CanSendRecent(CaptureSession session) => !_closing && Phase == RecordingPhase.Recording &&
        _recording?.Error is null && _recordingProfile == _settings.Current.ActiveProfileId && session.CanQueueText;

    public bool CanSend(CaptureSession session) => !_closing && session.CanQueueText &&
        (session.HasAttachments || CanSendRecording(session));

    public bool CanSendRecording(CaptureSession session)
    {
        if (_closing || CurrentRecording is not { } entry || _recordingProfile != _settings.Current.ActiveProfileId ||
            !CaptAction.SendTranscript.IsEnabled(session))
            return false;
        if (_excludeFinal) return false;
        if (IsFinishing) return !AnalyzeAfterStop && _recording?.Error is null;
        if (Phase == RecordingPhase.Recording) return _recording?.Error is null;
        return HasTranscript && Phase == RecordingPhase.Idle && _remaining != "" && !session.HasFinalAnalysis(entry);
    }
    public bool CanConfigure => !_closing && Phase == RecordingPhase.Idle;
    public bool CanToggle => !_closing && Phase is RecordingPhase.Idle or RecordingPhase.Recording;
    public bool CanExecute => !_closing && Phase switch
    {
        RecordingPhase.Idle => Source is not null,
        RecordingPhase.Recording or RecordingPhase.Refining => true,
        _ => false
    };
    public string CommandTitle => Phase switch
    {
        RecordingPhase.Idle => "Начать запись",
        RecordingPhase.Starting => "Запуск записи…",
        RecordingPhase.Recording => "Остановить запись",
        RecordingPhase.Draining => "Завершение записи…",
        RecordingPhase.Refining => "Оставить исходную",
        _ => "Отмена уточнения…"
    };

    public void LoadProfile()
    {
        if (!CanConfigure) return;
        var profile = _settings.Current.ActiveProfile;
        Language = profile.Language;
        Source = null;
        _explicitSource = false;
        if (profile.ProcessName is not null) RefreshSources();
        else ShowSelection();
    }

    public void RefreshSources()
    {
        if (!CanConfigure) return;
        ResolveSource();
        ShowSelection();
    }

    private void ResolveSource()
    {
        // A unique match restored from settings is not a manual choice between several processes.
        var previous = _explicitSource ? Source : null;
        AvailableSources = _listSources();
        var name = PreferredProcessName;
        var matches = AvailableSources.Where(s => s.Matches(name)).ToList();
        Source = previous is null ? null : matches.FirstOrDefault(previous.SameProcess);
        _explicitSource = Source is not null;
        if (Source is null && matches.Count == 1) Source = matches[0];
    }

    public void Configure(AudioSource? source, string language)
    {
        if (!CanConfigure) return;
        Source = source;
        _explicitSource = source is not null;
        Language = language;
        _settings.Update(settings =>
        {
            settings.ActiveProfile.ProcessName = source?.ProcessName;
            settings.ActiveProfile.Language = language;
        });
        ShowSelection();
    }

    public void SetLanguage(string language)
    {
        if (!CanConfigure || Language == language) return;
        Language = language;
        _settings.Update(settings => settings.ActiveProfile.Language = language);
        ShowSelection();
    }

    private void ShowSelection()
    {
        var name = PreferredProcessName;
        var status = Source is not null ? "Готово к записи · " + Source.Title
            : name is null ? "Выберите приложение для записи."
            : AvailableSources.Any(s => s.Matches(name))
                ? $"Открыто несколько процессов {name}. Выберите нужный источник."
                : $"Источник {name} недоступен. Обновите список или выберите другое приложение.";
        SetState(RecordingPhase.Idle, status);
    }

    public void ForgetRecording(RecordingEntry entry)
    {
        RecordingRemoved?.Invoke(entry);
        if (CurrentRecording?.Stem != entry.Stem || !CanConfigure) return;
        CurrentRecording = null;
        _remaining = null;
        _text.Clear();
        TranscriptChanged?.Invoke(null);
        SetState(RecordingPhase.Idle, "Запись удалена.");
    }

    private void SetState(RecordingPhase phase, string status)
    {
        Phase = phase;
        _status = status;
        Changed?.Invoke();
    }

    // The keyboard command never cancels a final pass. Skipping remains an explicit panel or tray action.
    public Task ToggleAsync() => CanToggle ? ExecuteAsync() : Task.CompletedTask;

    public Task ExecuteAsync()
    {
        if (CanConfigure) return StartFromProfileAsync();
        if (!CanExecute) return _transition;
        if (Phase == RecordingPhase.Refining)
        {
            SetState(RecordingPhase.Skipping, "Оставляю исходную расшифровку…");
            return _skipFinal!.CancelAsync();
        }
        return _transition = StopAsync(userRequested: true);
    }

    public Task StartFromProfileAsync(AudioSource? choice = null)
    {
        if (!CanConfigure) return Task.CompletedTask;
        ResolveSource();
        if (choice is not null)
        {
            // Confirm the exact process shown to the user, even if a replacement has the same name.
            var selected = AvailableSources.FirstOrDefault(choice.SameProcess);
            if (selected is null)
            {
                SetState(RecordingPhase.Idle, $"Процесс {choice.Title} закрылся. Выберите источник заново.");
                SourceRequired?.Invoke();
                return Task.CompletedTask;
            }
            Configure(selected, Language);
        }
        if (Source is null)
        {
            ShowSelection();
            SourceRequired?.Invoke();
            return Task.CompletedTask;
        }
        return _transition = StartAsync(Source);
    }

    private async Task StartAsync(AudioSource source)
    {
        var target = TranscriptTarget.FromProfile(_settings.Current);
        _recordingTarget = target;
        _afterStop = target is not null && _settings.Current.ActiveProfile.AfterStop == AfterStopAction.SaveAndAnalyze
            ? (target, true) : null;
        var previous = _text;
        _text = new();
        var generation = ++_generation;
        _recognitionError = null;
        SetState(RecordingPhase.Starting, "Загружаю модель распознавания…");
        TranscriptChanged?.Invoke(null);
        try
        {
            ActiveWav = Path.Combine(_musicFolder, "Capt",
                $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss_fff}_{source.Pid}.wav");
            var entry = RecordingEntry.FromCapt(ActiveWav);
            _recording = await _start(source, Language, ActiveWav,
                line => _meter.Dispatcher.BeginInvoke(() =>
                {
                    if (generation != _generation || string.IsNullOrWhiteSpace(line.Text)) return;
                    var addition = line + Environment.NewLine;
                    _text.Append(addition);
                    TranscriptChanged?.Invoke(addition);
                }),
                error => _meter.Dispatcher.BeginInvoke(() =>
                {
                    if (generation == _generation) _recognitionError = error.Message;
                }));
            CurrentRecording = entry;
            _savedInterval = null;
            _excludeFinal = false;
            _remaining = null;
            _recordingProfile = _settings.Current.ActiveProfileId;
        }
        catch (Exception error)
        {
            ActiveWav = null;
            _recordingTarget = null;
            _afterStop = null;
            ++_generation;
            _text = previous;
            TranscriptChanged?.Invoke(null);
            if (error is SourceUnavailableException && !_closing)
            {
                ResolveSource();
                SetState(RecordingPhase.Idle, error.Message + " Выберите источник заново.");
                SourceRequired?.Invoke();
            }
            else SetState(RecordingPhase.Idle, "Не удалось начать запись. " + error.GetBaseException().Message);
            return;
        }
        _meter.Start();
        UpdateStatus();
    }

    internal void Tick()
    {
        if (Phase != RecordingPhase.Recording) return;
        if (_recording!.Error is not null) _transition = StopAsync();
        else UpdateStatus();
    }

    private void UpdateStatus()
    {
        var volume = Source!.ReadVolume();
        _recording!.Gain = volume is >= 1f / ProcessAudioRecorder.MaxGain ? 1f / volume.Value : 1f;
        SetState(RecordingPhase.Recording, $"Идёт запись · {_recording.Recorded:hh\\:mm\\:ss}" +
            (_afterStop is { } send ? $" · после остановки текст получит {send.Target.Provider}" : "") +
            (volume == 0 ? " · звук приложения выключен" : "") +
            (_recognitionError is null ? "" : " · " + _recognitionError));
    }

    private async Task StopAsync(bool userRequested = false)
    {
        var recording = _recording!;
        _meter.Stop();
        using var skip = new CancellationTokenSource();
        _skipFinal = skip;
        if (_closing) skip.Cancel();
        SetState(RecordingPhase.Draining, "Дописываю последние фразы…");
        var progress = new Progress<string>(message =>
        {
            if (_skipFinal == skip && !skip.IsCancellationRequested)
                SetState(RecordingPhase.Refining, message);
        });
        string status;
        var completed = false;
        try
        {
            var updated = await recording.StopAsync(progress, skip.Token);
            completed = recording.LiveCompleted && recording.Error is null && !skip.IsCancellationRequested;
            status = updated
                ? "Чистовая расшифровка готова. Файлы сохранены в " + CurrentRecording!.Folder
                : recording.Lines.Count == 0 ? "Запись сохранена. Речь не распознана."
                : "Чистовая версия неполная. Сохранена исходная расшифровка.";
        }
        catch (OperationCanceledException) when (skip.IsCancellationRequested)
        {
            status = "Чистовой проход отменён. Сохранена исходная расшифровка.";
        }
        catch (Exception error)
        {
            status = (recording.LiveCompleted
                ? "Чистовой проход не удался. Исходная расшифровка сохранена. "
                : "Ошибка при завершении записи. ") + error.GetBaseException().Message;
        }
        _skipFinal = null;
        ++_generation;
        // The last UI callbacks can still be queued. Lines is authoritative after the writer and final pass finish.
        var lines = recording.Lines;
        _savedInterval = new(recording.LastBoundary, recording.Recorded.TotalSeconds);
        _text = new StringBuilder(string.Join(Environment.NewLine, TranscriptSlice.Remaining(lines, 0)));
        _remaining = recording.LastBoundary > 0
            ? string.Join(Environment.NewLine, TranscriptSlice.Remaining(lines, recording.LastBoundary)) : null;
        RecordingTranscript? request = null;
        if (_afterStop is { } send && userRequested && !_closing)
        {
            if (!completed) status += " Отправка пропущена.";
            else if (_text.Length == 0) status = "Речь не распознана. Текст не отправлен.";
            else if (_remaining == "") status += " После последней метки новых фраз нет.";
            else request = new(CurrentRecording!, RemainingTranscript, send.Target, send.FromProfile);
        }
        var manual = _manualFinal;
        _manualFinal = null;
        _recordingTarget = null;
        _afterStop = null;
        _recording = null;
        ActiveWav = null;
        if (!_closing && !_excludeFinal && userRequested && completed && request is null && _text.Length > 0 && _remaining != "")
            TranscriptBuffered?.Invoke(new(CurrentRecording!, RemainingTranscript, Interval: _savedInterval));
        TranscriptChanged?.Invoke(null);
        SetState(RecordingPhase.Idle, status);
        if (!_closing) RecordingFinished?.Invoke();
        if (manual is not null)
        {
            if (completed && userRequested && !_closing) manual.TrySetResult(RemainingFragment);
            else manual.TrySetCanceled();
        }
        else if (!_closing && request is not null) AnalysisRequested?.Invoke(request);
    }

    public async Task FinishAsync()
    {
        _closing = true;
        Changed?.Invoke();
        if (_skipFinal is { } skip) await skip.CancelAsync();
        await _transition;
        if (_recording is not null) await (_transition = StopAsync());
        _sources.Dispose();
    }
}
