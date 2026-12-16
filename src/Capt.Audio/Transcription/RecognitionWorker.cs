using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace Capt.Audio.Transcription;

/// <summary>
/// Messages between Capt and its recognition worker process. One request at a time, one answer per request,
/// over two anonymous pipes (not stdout, so nothing whisper.cpp prints can corrupt the stream).
/// </summary>
public static class WorkerProtocol
{
    public enum Kind : byte
    {
        // worker → app
        Ready = 1, LoadFailed = 2, Text = 20, Segments = 21, Error = 22,
        // app → worker
        Recognize = 10, Transcribe = 11, CrashForTest = 99,
    }

    public static void WriteSamples(BinaryWriter writer, float[] samples)
    {
        writer.Write(samples.Length);
        writer.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
    }

    public static float[] ReadSamples(BinaryReader reader)
    {
        var count = reader.ReadInt32();
        if (count is < 0 or > 16000 * 60 * 60 * 4) throw new InvalidDataException($"bad sample count {count}");
        var samples = new float[count];
        var bytes = MemoryMarshal.AsBytes(samples.AsSpan());
        var read = 0;
        while (read < bytes.Length)
        {
            var n = reader.BaseStream.Read(bytes[read..]);
            if (n == 0) throw new EndOfStreamException();
            read += n;
        }
        return samples;
    }

    public static void WriteNullable(BinaryWriter writer, string? value)
    {
        writer.Write(value is not null);
        if (value is not null) writer.Write(value);
    }

    public static string? ReadNullable(BinaryReader reader) => reader.ReadBoolean() ? reader.ReadString() : null;
}

/// <summary>The worker side: runs inside "Capt.exe --speech-worker …" and serves requests until the app goes away.</summary>
public static class RecognitionWorker
{
    /// <summary>
    /// Arguments: --in &lt;pipe handle&gt; --out &lt;pipe handle&gt; [--turbo path] [--small path] [--cpu] [--fake].
    /// --fake answers without a model (for tests of the plumbing).
    /// </summary>
    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    public static int Run(string[] args)
    {
        // A crash must end the worker quietly (the app restarts it), not open a Windows Error Reporting dialog.
        SetErrorMode(0x0001 /* SEM_FAILCRITICALERRORS */ | 0x0002 /* SEM_NOGPFAULTERRORBOX */);
        string Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault() ?? "";
        using var input = new AnonymousPipeClientStream(PipeDirection.In, Arg("--in"));
        using var output = new AnonymousPipeClientStream(PipeDirection.Out, Arg("--out"));
        using var reader = new BinaryReader(input, Encoding.UTF8);
        using var writer = new BinaryWriter(output, Encoding.UTF8);

        IPhraseRecognizer recognizer;
        try
        {
            recognizer = args.Contains("--fake")
                ? new FakeWorkerRecognizer()
                : WhisperPhraseRecognizer.Load(new WhisperModels(Arg("--turbo"), Arg("--small")), preferGpu: !args.Contains("--cpu"));
        }
        catch (Exception error)
        {
            writer.Write((byte)WorkerProtocol.Kind.LoadFailed);
            writer.Write(error.Message);
            writer.Flush();
            return 2;
        }

        using (recognizer)
        {
            writer.Write((byte)WorkerProtocol.Kind.Ready);
            writer.Write(recognizer.Backend);
            writer.Flush();
            while (true)
            {
                WorkerProtocol.Kind kind;
                try { kind = (WorkerProtocol.Kind)reader.ReadByte(); }
                catch (EndOfStreamException) { return 0; } // the app closed the pipe: we are done
                catch (IOException) { return 0; }

                switch (kind)
                {
                    case WorkerProtocol.Kind.CrashForTest:
                        // Simulates a native crash (like a GGML_ASSERT in the GPU backend): no clean-up, no answer.
                        Environment.FailFast("crash requested by test");
                        return 3;

                    case WorkerProtocol.Kind.Recognize:
                    {
                        var language = reader.ReadString();
                        var prompt = WorkerProtocol.ReadNullable(reader);
                        var samples = WorkerProtocol.ReadSamples(reader);
                        try
                        {
                            var result = recognizer.RecognizeAsync(samples, language, prompt).GetAwaiter().GetResult();
                            writer.Write((byte)WorkerProtocol.Kind.Text);
                            writer.Write(result.Text);
                            writer.Write(result.Language);
                        }
                        catch (Exception error) { WriteError(writer, error); }
                        break;
                    }

                    case WorkerProtocol.Kind.Transcribe:
                    {
                        var language = reader.ReadString();
                        var samples = WorkerProtocol.ReadSamples(reader);
                        try
                        {
                            var segments = recognizer.TranscribeAsync(samples, language).GetAwaiter().GetResult();
                            writer.Write((byte)WorkerProtocol.Kind.Segments);
                            writer.Write(segments.Count);
                            foreach (var s in segments)
                            {
                                writer.Write(s.Start);
                                writer.Write(s.End);
                                writer.Write(s.Text);
                            }
                        }
                        catch (Exception error) { WriteError(writer, error); }
                        break;
                    }

                    default:
                        return 4; // protocol out of sync: let the app restart us
                }
                writer.Flush();
            }
        }
    }

    private static void WriteError(BinaryWriter writer, Exception error)
    {
        writer.Write((byte)WorkerProtocol.Kind.Error);
        writer.Write(error.Message);
    }

    /// <summary>Answers instantly without a model: "lang:sampleCount".</summary>
    private sealed class FakeWorkerRecognizer : IPhraseRecognizer
    {
        public string Backend => "fake worker";

        public Task<RecognizedText> RecognizeAsync(float[] samples, string language, string? prompt, CancellationToken cancellation = default)
        {
            // Language "crash" dies mid-request, the way a native GPU-backend failure would.
            if (language == "crash") Environment.FailFast("crash requested by test");
            return Task.FromResult(new RecognizedText($"{language}:{samples.Length}" + (prompt is null ? "" : $" after '{prompt}'"), language));
        }

        public Task<IReadOnlyList<TimedText>> TranscribeAsync(float[] samples, string language, CancellationToken cancellation = default) =>
            Task.FromResult<IReadOnlyList<TimedText>>([new(0, samples.Length / 16000.0, $"{language}:{samples.Length}")]);

        public void Dispose() { }
    }
}

/// <summary>The worker process crashed or stopped answering; the next request starts a new one.</summary>
public sealed class WorkerCrashedException(string message) : Exception(message);

/// <summary>
/// <see cref="IPhraseRecognizer"/> backed by a separate worker process, so a native crash in whisper.cpp or the GPU
/// driver takes down only the worker: the current phrase fails, the next one starts a fresh worker.
/// Calls must not overlap (the transcription queue already guarantees that).
/// </summary>
public sealed class RemotePhraseRecognizer : IPhraseRecognizer
{
    private readonly string _fileName;
    private readonly IReadOnlyList<string> _arguments;
    private readonly TimeSpan _loadTimeout;
    private Process? _process;
    private AnonymousPipeServerStream? _toWorker, _fromWorker;
    private BinaryWriter? _writer;
    private BinaryReader? _reader;

    /// <param name="fileName">Executable that runs <see cref="RecognitionWorker.Run"/> for these arguments.</param>
    /// <param name="arguments">Arguments before the pipe handles, e.g. ["--speech-worker", "--turbo", path, "--small", path].</param>
    public RemotePhraseRecognizer(string fileName, IReadOnlyList<string> arguments, TimeSpan? loadTimeout = null)
    {
        _fileName = fileName;
        _arguments = arguments;
        _loadTimeout = loadTimeout ?? TimeSpan.FromMinutes(2);
    }

    public string Backend { get; private set; } = "";

    /// <summary>How many times the worker had to be started again after a crash.</summary>
    public int Restarts { get; private set; }

    /// <summary>Raised (on the queue thread) with a human-readable note when the worker crashed or came back.</summary>
    public event Action<string>? StatusChanged;

    public int? WorkerProcessId => _process is { HasExited: false } p ? p.Id : null;

    /// <summary>Starts the worker and waits until its model is loaded.</summary>
    public async Task StartAsync()
    {
        Stop();
        _toWorker = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        _fromWorker = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var info = new ProcessStartInfo(_fileName) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in _arguments) info.ArgumentList.Add(argument);
        info.ArgumentList.Add("--in");
        info.ArgumentList.Add(_toWorker.GetClientHandleAsString());
        info.ArgumentList.Add("--out");
        info.ArgumentList.Add(_fromWorker.GetClientHandleAsString());
        _process = Process.Start(info) ?? throw new InvalidOperationException("worker did not start");
        _toWorker.DisposeLocalCopyOfClientHandle();
        _fromWorker.DisposeLocalCopyOfClientHandle();
        _writer = new BinaryWriter(_toWorker, Encoding.UTF8);
        _reader = new BinaryReader(_fromWorker, Encoding.UTF8);

        var hello = await ReadAsync(r =>
        {
            var kind = (WorkerProtocol.Kind)r.ReadByte();
            return (kind, r.ReadString());
        }, _loadTimeout);
        if (hello.kind == WorkerProtocol.Kind.LoadFailed)
        {
            Stop();
            throw new InvalidOperationException(hello.Item2);
        }
        Backend = hello.Item2;
        _everStarted = true;
    }

    public async Task<RecognizedText> RecognizeAsync(float[] samples, string language, string? prompt,
                                                     CancellationToken cancellation = default)
    {
        await EnsureRunningAsync();
        return await CallAsync(w =>
        {
            w.Write((byte)WorkerProtocol.Kind.Recognize);
            w.Write(language);
            WorkerProtocol.WriteNullable(w, prompt);
            WorkerProtocol.WriteSamples(w, samples);
        }, r => (WorkerProtocol.Kind)r.ReadByte() switch
        {
            WorkerProtocol.Kind.Text => new RecognizedText(r.ReadString(), r.ReadString()),
            WorkerProtocol.Kind.Error => throw new InvalidOperationException(r.ReadString()),
            var other => throw new InvalidDataException($"unexpected answer {other}"),
        }, cancellation);
    }

    public async Task<IReadOnlyList<TimedText>> TranscribeAsync(float[] samples, string language,
                                                                CancellationToken cancellation = default)
    {
        await EnsureRunningAsync();
        return await CallAsync(w =>
        {
            w.Write((byte)WorkerProtocol.Kind.Transcribe);
            w.Write(language);
            WorkerProtocol.WriteSamples(w, samples);
        }, r =>
        {
            switch ((WorkerProtocol.Kind)r.ReadByte())
            {
                case WorkerProtocol.Kind.Segments:
                    var count = r.ReadInt32();
                    var list = new List<TimedText>(count);
                    for (var i = 0; i < count; i++) list.Add(new TimedText(r.ReadDouble(), r.ReadDouble(), r.ReadString()));
                    return (IReadOnlyList<TimedText>)list;
                case WorkerProtocol.Kind.Error:
                    throw new InvalidOperationException(r.ReadString());
                default:
                    throw new InvalidDataException("unexpected answer");
            }
        }, cancellation);
    }

    /// <summary>Test hook: makes the worker die like a native crash would.</summary>
    public void CrashWorkerForTest()
    {
        _writer!.Write((byte)WorkerProtocol.Kind.CrashForTest);
        _writer.Flush();
        _process!.WaitForExit(10_000);
    }

    private bool _everStarted;

    private async Task EnsureRunningAsync()
    {
        if (_process is { HasExited: false }) return;
        var first = !_everStarted;
        if (!first)
        {
            Restarts++;
            StatusChanged?.Invoke("Процесс распознавания упал — перезапускаю…");
        }
        await StartAsync();
        if (!first) StatusChanged?.Invoke(Backend);
    }

    private async Task<T> CallAsync<T>(Action<BinaryWriter> request, Func<BinaryReader, T> answer, CancellationToken cancellation)
    {
        try
        {
            request(_writer!);
            _writer!.Flush();
        }
        catch (IOException)
        {
            throw Crashed();
        }
        using var registration = cancellation.Register(Stop); // closing pipes unblocks the read
        try
        {
            return await ReadAsync(answer, Timeout.InfiniteTimeSpan);
        }
        catch (Exception error) when (error is EndOfStreamException or IOException or ObjectDisposedException)
        {
            cancellation.ThrowIfCancellationRequested();
            throw Crashed();
        }
    }

    private Exception Crashed()
    {
        var code = _process is { HasExited: true } p ? $" (код {p.ExitCode})" : "";
        Stop();
        return new WorkerCrashedException($"Процесс распознавания аварийно завершился{code}; фраза пропущена, перезапускаю");
    }

    private Task<T> ReadAsync<T>(Func<BinaryReader, T> read, TimeSpan timeout)
    {
        var reader = _reader!;
        var task = Task.Run(() => read(reader));
        if (timeout == Timeout.InfiniteTimeSpan) return task;
        return task.WaitAsync(timeout);
    }

    private void Stop()
    {
        _writer?.Dispose(); _writer = null;
        _reader?.Dispose(); _reader = null;
        _toWorker?.Dispose(); _toWorker = null;
        _fromWorker?.Dispose(); _fromWorker = null;
        if (_process is { } process)
        {
            // The worker exits by itself when its input pipe closes; kill it if it does not.
            try { if (!process.WaitForExit(3000)) process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            process.Dispose();
            _process = null;
        }
    }

    public void Dispose() => Stop();
}
