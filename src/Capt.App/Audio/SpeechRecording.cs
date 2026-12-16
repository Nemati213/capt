using System.IO;
using System.Diagnostics;
using Capt.Audio;
using Capt.Audio.Transcription;

namespace Capt.App.Audio;

internal sealed class SpeechRecording(ProcessAudioRecorder recorder, LiveTranscriber live, TranscriptionQueue queue)
{
    private static string Executable => string.Equals(Path.GetFileName(Environment.ProcessPath),
        "Capt.exe", StringComparison.OrdinalIgnoreCase) ? Environment.ProcessPath! : Path.Combine(AppContext.BaseDirectory, "Capt.exe");

    public ProcessAudioRecorder Recorder { get; } = recorder;
    public bool LiveCompleted { get; private set; }
    private IReadOnlyList<TranscriptLine>? _final;
    public IReadOnlyList<TranscriptLine> Lines => _final ?? live.Lines;

    public static async Task<SpeechRecording> StartAsync(int pid, DateTime processStart, string language, string file,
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
            using var target = Process.GetProcessById(pid);
            if (target.StartTime != processStart || target.HasExited)
                throw new InvalidOperationException("Выбранное приложение уже закрылось.");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var format = ProcessAudioRecorder.Format;
            live = new LiveTranscriber(queue, new SileroVad(models.VadPath),
                format.SampleRate, format.Channels, language, Path.ChangeExtension(file, ".txt"));
            live.LineRecognized += onLine;
            live.Failed += onError;
            var recorder = await ProcessAudioRecorder.StartAsync(pid, false, file, live.OnSamples).ConfigureAwait(false);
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
            progress.Report("Уточняю расшифровку. До завершения в ИИ можно отправить только исходный текст.");
            _final = await FinalPass.RunAsync(Recorder.Path, live, queue, skipFinal, progress).ConfigureAwait(false);
            return _final is not null;
        }
        finally
        {
            await queue.DisposeAsync().ConfigureAwait(false);
        }
    }
}
