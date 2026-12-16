using System.IO;
using System.Text;
using System.Windows.Threading;
using Capt.Audio;
using Capt.Audio.Transcription;
using Capt.Core;

namespace Capt.App.Audio;

internal enum RecordingPhase { Idle, Starting, Recording, Draining, Refining, Skipping }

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
    // Null replaces the whole text. Ordinary live updates only append the new phrase.
    public event Action<string?>? TranscriptChanged;
    public RecordingPhase Phase { get; private set; }
    public string Status { get; private set; } = "Выберите приложение для записи.";
    public AudioSource? Source { get; private set; }
    public IReadOnlyList<AudioSource> AvailableSources { get; private set; } = [];
    public string Language { get; private set; } = "ru";
    public RecordingEntry? CurrentRecording { get; private set; }
    public string? ActiveWav { get; private set; }
    public string CurrentTranscript => _text.ToString();
    public bool HasTranscript => !_closing && Phase != RecordingPhase.Starting && _text.Length > 0;
    public bool CanSend(CaptureSession session) => HasTranscript && CaptAction.SendTranscript.IsEnabled(session);
    public bool CanConfigure => !_closing && Phase == RecordingPhase.Idle;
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
        if (profile.ProcessName is not null) RefreshSources();
        else ShowSelection();
    }

    public void RefreshSources()
    {
        if (!CanConfigure) return;
        var previous = Source;
        AvailableSources = _listSources();
        var name = _settings.Current.ActiveProfile.ProcessName;
        var matches = AvailableSources.Where(s => string.Equals(s.ProcessName, name, StringComparison.OrdinalIgnoreCase)).ToList();
        Source = matches.FirstOrDefault(s => s.Pid == previous?.Pid && s.ProcessStart == previous.ProcessStart)
                 ?? (matches.Count == 1 ? matches[0] : null);
        ShowSelection();
    }

    public void Configure(AudioSource? source, string language)
    {
        if (!CanConfigure) return;
        Source = source;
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
        var name = _settings.Current.ActiveProfile.ProcessName;
        var status = Source is not null ? "Готово к записи · " + Source.Title
            : name is null ? "Выберите приложение для записи."
            : AvailableSources.Any(s => string.Equals(s.ProcessName, name, StringComparison.OrdinalIgnoreCase))
                ? $"Открыто несколько процессов {name}. Выберите нужный источник."
                : $"Источник {name} недоступен. Обновите список или выберите другое приложение.";
        SetState(RecordingPhase.Idle, status);
    }

    public void ForgetRecording(RecordingEntry entry)
    {
        if (CurrentRecording?.Stem != entry.Stem || !CanConfigure) return;
        CurrentRecording = null;
        _text.Clear();
        TranscriptChanged?.Invoke(null);
        SetState(RecordingPhase.Idle, "Запись удалена.");
    }

    private void SetState(RecordingPhase phase, string status)
    {
        Phase = phase;
        Status = status;
        Changed?.Invoke();
    }

    public Task ExecuteAsync()
    {
        if (!CanExecute) return _transition;
        if (Phase == RecordingPhase.Refining)
        {
            SetState(RecordingPhase.Skipping, "Оставляю исходную расшифровку…");
            return _skipFinal!.CancelAsync();
        }
        return _transition = Phase == RecordingPhase.Idle ? StartAsync(Source!) : StopAsync();
    }

    private async Task StartAsync(AudioSource source)
    {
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
                    if (generation != _generation) return;
                    var addition = line + Environment.NewLine;
                    _text.Append(addition);
                    TranscriptChanged?.Invoke(addition);
                }),
                error => _meter.Dispatcher.BeginInvoke(() =>
                {
                    if (generation == _generation) _recognitionError = error.Message;
                }));
            CurrentRecording = entry;
        }
        catch (Exception error)
        {
            ActiveWav = null;
            ++_generation;
            _text = previous;
            TranscriptChanged?.Invoke(null);
            SetState(RecordingPhase.Idle, "Не удалось начать запись. " + error.GetBaseException().Message);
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
            (volume == 0 ? " · звук приложения выключен" : "") +
            (_recognitionError is null ? "" : " · " + _recognitionError));
    }

    private async Task StopAsync()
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
        try
        {
            var updated = await recording.StopAsync(progress, skip.Token);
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
        _text = new StringBuilder(string.Join(Environment.NewLine, recording.Lines));
        _recording = null;
        ActiveWav = null;
        TranscriptChanged?.Invoke(null);
        SetState(RecordingPhase.Idle, status);
        if (!_closing) RecordingFinished?.Invoke();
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
