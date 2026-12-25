using System.IO;
using System.Windows.Threading;
using Capt.Audio.Transcription;

namespace Capt.App.Audio;

internal interface IVoiceRecognizer : IDisposable
{
    /// <summary>The model still has to be loaded, which takes much longer than the recognition itself.</summary>
    bool IsLoading { get; }
    void Prepare();
    Task<string> RecognizeAsync(float[] samples16k, CancellationToken cancellation);
}

/// <summary>
/// Local recognition of a spoken question. A running recording lends its model. Otherwise the model is loaded when
/// the user starts to speak and stays for a few minutes, because loading takes 11–18 s and the model 0.8 GB.
/// </summary>
internal sealed class VoiceRecognizer : IVoiceRecognizer
{
    internal static readonly TimeSpan KeepLoaded = TimeSpan.FromMinutes(5);

    private readonly RecordingSession _recording;
    private readonly DispatcherTimer _unload = new() { Interval = KeepLoaded };
    private Task<TranscriptionQueue>? _queue;
    private int _users;

    public VoiceRecognizer(RecordingSession recording)
    {
        _recording = recording;
        _recording.Changed += OnRecordingChanged;
        _unload.Tick += (_, _) => Unload();
    }

    private bool Borrowing => _recording.Phase == RecordingPhase.Recording;
    public bool IsLoading => !Borrowing && _queue is { IsCompleted: false };

    public void Prepare()
    {
        if (Borrowing) return;
        // Also after a short tap that never gets to the recognition.
        Restart(_unload);
        if (_queue is { IsFaulted: true }) _queue = null;
        _queue ??= Task.Run(async () =>
        {
            var worker = SpeechRecording.CreateWorker(SpeechRecording.LoadModels());
            try { await worker.StartAsync().ConfigureAwait(false); }
            catch
            {
                worker.Dispose();
                throw;
            }
            return new TranscriptionQueue(worker);
        });
    }

    public async Task<string> RecognizeAsync(float[] samples16k, CancellationToken cancellation)
    {
        _users++;
        try
        {
            using var vad = await Task.Run(() => new SileroVad(SpeechRecording.LoadModels().VadPath), cancellation);
            SpokenText.Transcribe transcribe;
            if (Borrowing) transcribe = _recording.TranscribeAsync;
            else
            {
                Prepare();
                var queue = await _queue!.WaitAsync(cancellation);
                transcribe = queue.TranscribeFileAsync;
            }
            return await SpokenText.RecognizeAsync(samples16k, _recording.Language, vad, transcribe, cancellation);
        }
        finally
        {
            _users--;
            if (Borrowing) Unload();
            else Restart(_unload);
        }
    }

    private static void Restart(DispatcherTimer timer)
    {
        timer.Stop();
        timer.Start();
    }

    // A recording loads its own model. Two of them would not fit into memory together with everything else.
    private void OnRecordingChanged()
    {
        if (_recording.Phase is RecordingPhase.Starting or RecordingPhase.Recording) Unload();
    }

    private void Unload()
    {
        if (_users > 0) return;
        _unload.Stop();
        if (_queue is not { } queue) return;
        _queue = null;
        _ = DisposeAsync(queue);
    }

    private static async Task DisposeAsync(Task<TranscriptionQueue> loading)
    {
        try { await (await loading.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { /* The model failed to load, so there is nothing to release. */ }
    }

    public void Dispose()
    {
        _recording.Changed -= OnRecordingChanged;
        _users = 0;
        Unload();
    }
}
