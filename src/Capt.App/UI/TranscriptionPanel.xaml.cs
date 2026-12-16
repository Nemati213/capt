using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Capt.App.Audio;
using Capt.Audio;
using Capt.Core;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Capt.App.UI;

internal partial class TranscriptionPanel : UserControl
{
    private sealed record AudioSource(int Pid, DateTime ProcessStart, string Title)
    {
        public List<AudioSessionControl> Sessions { get; } = [];
    }

    private readonly List<AudioSource> _sources = [];
    private readonly DispatcherTimer _meter = new() { Interval = TimeSpan.FromSeconds(1) };
    private SpeechRecording? _recording;
    private Task _transition = Task.CompletedTask;
    private CancellationTokenSource? _skipFinal;
    private bool _closing;
    private string? _recognitionError;
    private int _generation;
    internal RecordingEntry? CurrentRecording { get; private set; }
    internal string? ActiveWav { get; private set; }

    internal void ForgetRecording(RecordingEntry entry)
    {
        if (CurrentRecording?.Stem != entry.Stem || _recording is not null) return;
        CurrentRecording = null;
        Transcript.Clear();
        Status.Text = "Запись удалена.";
    }

    internal string CurrentTranscript => _recording is { } recording
        ? string.Join(Environment.NewLine, recording.Lines)
        : Transcript.Text;

    public TranscriptionPanel()
    {
        InitializeComponent();
        _meter.Tick += OnTick;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_closing && _recording is null && _transition.IsCompleted && _sources.Count == 0) RefreshSources();
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => RefreshSources();

    private void RefreshSources()
    {
        var selected = (Source.SelectedItem as AudioSource)?.Pid;
        ReleaseSources();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var endpoint in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using var device = endpoint;
                var manager = device.AudioSessionManager;
                manager.RefreshSessions();
                var sessions = manager.Sessions;
                if (sessions is null) continue;
                for (var i = 0; i < sessions.Count; i++)
                {
                    var session = sessions[i];
                    try
                    {
                        var pid = (int)session.GetProcessID;
                        if (pid <= 0 || pid == Environment.ProcessId || session.IsSystemSoundsSession ||
                            session.State == AudioSessionState.AudioSessionStateExpired) continue;
                        var source = _sources.Find(item => item.Pid == pid);
                        if (source is null)
                        {
                            using var process = Process.GetProcessById(pid);
                            source = new AudioSource(pid, process.StartTime, $"{process.ProcessName} · PID {pid}");
                            _sources.Add(source);
                        }
                        source.Sessions.Add(session);
                        session = null;
                    }
                    catch (Exception error) when (error is ArgumentException or InvalidOperationException or
                                                   System.ComponentModel.Win32Exception or COMException)
                    {
                        // Audio sessions can disappear during enumeration.
                    }
                    finally { session?.Dispose(); }
                }
            }
        }
        catch (COMException) { /* Process loopback can work even when the mixer is unavailable. */ }
        var useProcesses = _sources.Count == 0;
        if (useProcesses) AddProcesses();
        Source.ItemsSource = _sources.OrderBy(item => item.Title).ToList();
        Source.SelectedItem = _sources.Find(item => item.Pid == selected);
        if (Source.SelectedIndex < 0 && !useProcesses && Source.Items.Count > 0) Source.SelectedIndex = 0;
        Status.Text = useProcesses ? "Выберите процесс приложения для записи." : "Выберите приложение для записи.";
        RecordButton.IsEnabled = Source.SelectedItem is not null;
    }

    private void AddProcesses()
    {
        using var self = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id != self.Id && process.SessionId == self.SessionId)
                        _sources.Add(new AudioSource(process.Id, process.StartTime, $"{process.ProcessName} · PID {process.Id}"));
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Process exited or belongs to a protected application.
                }
            }
        }
    }

    private void OnSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        RecordButton.IsEnabled = Source.SelectedItem is not null;
    }

    private void ReleaseSources()
    {
        Source.ItemsSource = null;
        foreach (var source in _sources)
            foreach (var session in source.Sessions) session.Dispose();
        _sources.Clear();
    }

    private async void OnRecord(object sender, RoutedEventArgs e)
    {
        if (_skipFinal is { } skip)
        {
            RecordButton.IsEnabled = false;
            Status.Text = "Оставляю исходную расшифровку…";
            await skip.CancelAsync();
            return;
        }
        if (_closing || !_transition.IsCompleted || Source.SelectedItem is not AudioSource source) return;
        _transition = _recording is null ? StartAsync(source) : StopAsync();
        await _transition;
    }

    private async Task StartAsync(AudioSource source)
    {
        RecordButton.IsEnabled = Source.IsEnabled = RefreshButton.IsEnabled = LanguagePicker.IsEnabled = false;
        Status.Text = "Загружаю модель распознавания…";
        var previous = Transcript.Text;
        Transcript.Clear();
        try
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Capt",
                $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss_fff}_{source.Pid}.wav");
            var entry = RecordingEntry.FromCapt(file);
            ActiveWav = file;
            var language = (string)((ComboBoxItem)LanguagePicker.SelectedItem).Tag;
            _recognitionError = null;
            var generation = ++_generation;
            _recording = await SpeechRecording.StartAsync(source.Pid, source.ProcessStart, language, file,
                line => Dispatcher.BeginInvoke(() =>
                {
                    if (generation != _generation) return;
                    Transcript.AppendText(line + Environment.NewLine);
                    Transcript.ScrollToEnd();
                }),
                error => Dispatcher.BeginInvoke(() => { if (generation == _generation) _recognitionError = error.Message; }));
            CurrentRecording = entry;
            RecordButton.Content = "Стоп";
            UpdateRecordingStatus(source);
            _meter.Start();
        }
        catch (Exception error)
        {
            ActiveWav = null;
            ++_generation;
            Transcript.Text = previous;
            Status.Text = "Не удалось начать запись. " + error.GetBaseException().Message;
        }
        finally
        {
            Source.IsEnabled = RefreshButton.IsEnabled = LanguagePicker.IsEnabled = _recording is null;
            RecordButton.IsEnabled = true;
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_recording is null || Source.SelectedItem is not AudioSource source) return;
        if (_recording.Recorder.Error is not null) { _transition = StopAsync(); return; }
        UpdateRecordingStatus(source);
    }

    private void UpdateRecordingStatus(AudioSource source)
    {
        var recorder = _recording!.Recorder;
        float? volume = null;
        foreach (var session in source.Sessions)
        {
            try
            {
                var control = session.SimpleAudioVolume;
                volume = Math.Max(volume ?? 0, control.Mute ? 0 : control.Volume);
            }
            catch (COMException) { /* Session ended. */ }
        }
        recorder.Gain = volume is >= 1f / ProcessAudioRecorder.MaxGain ? 1f / volume.Value : 1f;
        Status.Text = $"Идёт запись · {recorder.Recorded:hh\\:mm\\:ss}" +
            (volume == 0 ? " · звук приложения выключен" : "") +
            (_recognitionError is null ? "" : " · " + _recognitionError);
    }

    private async Task StopAsync()
    {
        if (_recording is not { } recording) return;
        _meter.Stop();
        RecordButton.IsEnabled = false;
        Status.Text = "Дописываю последние фразы…";
        using var skip = new CancellationTokenSource();
        _skipFinal = skip;
        if (_closing) skip.Cancel();
        var progress = new Progress<string>(message =>
        {
            if (_skipFinal != skip || skip.IsCancellationRequested) return;
            Status.Text = message;
            RecordButton.Content = "Оставить исходную";
            RecordButton.IsEnabled = true;
        });
        try
        {
            var updated = await recording.StopAsync(progress, skip.Token);
            Status.Text = updated
                ? "Чистовая расшифровка готова. Файлы сохранены в " + Path.GetDirectoryName(recording.Recorder.Path)
                : recording.Lines.Count == 0 ? "Запись сохранена. Речь не распознана."
                : "Чистовая версия неполная. Сохранена исходная расшифровка.";
        }
        catch (OperationCanceledException) when (skip.IsCancellationRequested)
        {
            Status.Text = "Чистовой проход отменён. Сохранена исходная расшифровка.";
        }
        catch (Exception error)
        {
            var message = recording.LiveCompleted
                ? "Чистовой проход не удался. Исходная расшифровка сохранена. "
                : "Ошибка при завершении записи. ";
            Status.Text = message + error.GetBaseException().Message;
        }
        finally
        {
            _skipFinal = null;
            ++_generation;
            Transcript.Text = string.Join(Environment.NewLine, recording.Lines);
            _recording = null;
            ActiveWav = null;
            RecordButton.Content = "Начать запись";
            RecordButton.IsEnabled = Source.IsEnabled = RefreshButton.IsEnabled = LanguagePicker.IsEnabled = true;
        }
    }

    internal async Task FinishAsync()
    {
        _closing = true;
        IsEnabled = false;
        if (_skipFinal is { } skip) await skip.CancelAsync();
        await _transition;
        await StopAsync();
        ReleaseSources();
    }
}
