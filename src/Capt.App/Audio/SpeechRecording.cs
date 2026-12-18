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
    private IReadOnlyList<TranscriptLine>? _final;
    public IReadOnlyList<TranscriptLine> Lines => _final ?? live.Lines;

    public static async Task<ISpeechRecording> StartAsync(AudioSource source, string language, string file,
                                                          Action<TranscriptLine> onLine, Action<Exception> onError)
    {
        var models = SpeechModels.LoadPaths(Path.GetDirectoryName(Executable)!);
        var recognizer = new RemotePhraseRecognizer(Executable,
            ["--speech-worker", "--turbo", models.Whisper.TurboPath,
             "--small", models.Whisper.SmallPath]);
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
        }
    }
}
