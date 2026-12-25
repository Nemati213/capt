using System.IO;
using Capt.Audio;
using Capt.Audio.Transcription;

namespace Capt.App.Audio;

internal interface ISpeechRecording
{
    TimeSpan Recorded { get; }
    float Gain { set; }
    Exception? Error { get; }
    bool LiveCompleted { get; }
    double LastBoundary { get; }
    Task<TranscriptSlice> MarkAsync();
    Task<TranscriptSlice> RecentAsync(double seconds);
    /// <summary>Recognizes other speech with the loaded model. The recording does not change.</summary>
    Task<IReadOnlyList<TimedText>> TranscribeAsync(float[] samples16k, string language,
        IReadOnlyList<(double Start, double End)> speech, CancellationToken cancellation);
    IReadOnlyList<TranscriptLine> Lines { get; }
    Task<bool> StopAsync(IProgress<string> progress, CancellationToken skipFinal);
}

internal sealed class SpeechRecording(ProcessAudioRecorder recorder, LiveTranscriber live, TranscriptionQueue queue)
    : ISpeechRecording
{
    private static string Executable => string.Equals(Path.GetFileName(Environment.ProcessPath),
        "Capt.exe", StringComparison.OrdinalIgnoreCase) ? Environment.ProcessPath! : Path.Combine(AppContext.BaseDirectory, "Capt.exe");

    private ProcessAudioRecorder Recorder { get; } = recorder;
    public TimeSpan Recorded => Recorder.Recorded;
    public float Gain { set => Recorder.Gain = value; }
    public Exception? Error => Recorder.Error;
    public bool LiveCompleted { get; private set; }
    public double LastBoundary => live.LastBoundary;
    public Task<TranscriptSlice> MarkAsync() => live.MarkAsync();
    public Task<TranscriptSlice> RecentAsync(double seconds) => live.RecentAsync(seconds);
    public Task<IReadOnlyList<TimedText>> TranscribeAsync(float[] samples16k, string language,
        IReadOnlyList<(double Start, double End)> speech, CancellationToken cancellation) =>
        queue.TranscribeFileAsync(samples16k, language, speech, cancellation);
    private IReadOnlyList<TranscriptLine>? _final;
    public IReadOnlyList<TranscriptLine> Lines => _final ?? live.Lines;

    internal static SpeechModels LoadModels() => SpeechModels.LoadPaths(Path.GetDirectoryName(Executable)!);

    internal static RemotePhraseRecognizer CreateWorker(SpeechModels models, TimeSpan? loadTimeout = null) =>
        new(Executable, ["--speech-worker", "--turbo", models.Whisper.TurboPath, "--small", models.Whisper.SmallPath],
            loadTimeout);

    internal static async Task<string> ProbeAsync(CancellationToken cancellation)
    {
        var models = SpeechModels.LoadPaths(Path.GetDirectoryName(Executable)!);
        using var vad = new SileroVad(models.VadPath);
        var probability = vad.Probability(new float[PhraseSegmenter.FrameSize]);
        if (probability is not (>= 0 and <= 1)) throw new InvalidDataException();
        cancellation.ThrowIfCancellationRequested();
        using var worker = CreateWorker(models, TimeSpan.FromSeconds(45));
        await worker.StartAsync().WaitAsync(cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        await worker.TranscribeAsync(new float[16000], "ru", cancellation).ConfigureAwait(false);
        return worker.Backend;
    }

    public static async Task<ISpeechRecording> StartAsync(AudioSource source, string language, string file,
                                                          Action<TranscriptLine> onLine, Action<Exception> onError)
    {
        var models = SpeechModels.LoadPaths(Path.GetDirectoryName(Executable)!);
        var recognizer = CreateWorker(models);
        var queue = new TranscriptionQueue(recognizer);
        LiveTranscriber? live = null;
        try
        {
            await recognizer.StartAsync().ConfigureAwait(false);
            using var target = source.OpenTarget();
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var format = ProcessAudioRecorder.Format;
            live = new LiveTranscriber(queue, new SileroVad(models.VadPath),
                format.SampleRate, format.Channels, language, Path.ChangeExtension(file, ".txt"));
            live.LineRecognized += onLine;
            live.Failed += onError;
            if (target.HasExited) throw new SourceUnavailableException(source.ProcessName);
            var recorder = await ProcessAudioRecorder.StartAsync(source.Pid, false, file, live.OnSamples).ConfigureAwait(false);
            return new SpeechRecording(recorder, live, queue);
        }
        catch
        {
            if (live is not null) await live.DisposeAsync().ConfigureAwait(false);
            await queue.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<bool> StopAsync(IProgress<string> progress, CancellationToken skipFinal)
    {
        try
        {
            try
            {
                await Task.Run(Recorder.Dispose).ConfigureAwait(false);
                await live.CompleteAsync().ConfigureAwait(false);
            }
            finally
            {
                // Close the live TXT before the atomic replacement. Keep the model loaded.
                await live.DisposeAsync().ConfigureAwait(false);
            }
            if (Recorder.Error is { } error) throw new IOException("Запись прервалась.", error);
            LiveCompleted = true;
            skipFinal.ThrowIfCancellationRequested();
            progress.Report("Уточняю расшифровку.");
            _final = await FinalPass.RunAsync(Recorder.Path, live, queue, skipFinal, progress).ConfigureAwait(false);
            return _final is not null;
        }
        finally
        {
            await queue.DisposeAsync().ConfigureAwait(false);
            // The final pass reads the recording in blocks of up to 19 MB. Capt is idle afterwards, so .NET would keep
            // tens of megabytes of them until the next recording.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
    }
}
