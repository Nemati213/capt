using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Channels;

namespace Capt.Audio.Transcription;

/// <summary>One recognized phrase of one stream. Times are seconds from the start of that stream's recording.</summary>
public sealed record TranscriptLine(double Start, double End, string Text, string Language, TimeSpan Latency)
{
    /// <summary>"[00:01:23.4 – 00:01:30.1] text"</summary>
    public override string ToString() => $"[{Stamp(Start)} – {Stamp(End)}] {Text}";

    public static string Stamp(double seconds) =>
        TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss\.f", CultureInfo.InvariantCulture);
}

public static class FinalPass
{
    /// <summary>
    /// The final pass is normally better (longer context), but on music or singing Whisper may give up and return
    /// almost nothing. If it has less than half the words of the live text (and the live text is not trivial),
    /// the live text is kept.
    /// </summary>
    public static (IReadOnlyList<TranscriptLine> Lines, bool UsedFinal) Choose(IReadOnlyList<TranscriptLine> live,
                                                                               IReadOnlyList<TranscriptLine> final)
    {
        static int Words(IEnumerable<TranscriptLine> lines) =>
            lines.Sum(l => l.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        var liveWords = Words(live);
        var finalWords = Words(final);
        return finalWords == 0 || (liveWords >= 5 && finalWords * 2 < liveWords) ? (live, false) : (final, true);
    }

    /// <summary>Run after draining and closing the live writer, while the recognition queue is still open.</summary>
    public static async Task<IReadOnlyList<TranscriptLine>?> RunAsync(
        string wavPath, LiveTranscriber live, TranscriptionQueue queue, CancellationToken cancellation = default,
        IProgress<string>? progress = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var speech = live.SpeechIntervals;
        if (speech.Count == 0) return null;
        var language = live.Language;
        var boundary = live.LastBoundary;
        var segments = await Task.Run(() => TranscribeBlocksAsync(wavPath, speech, language, queue, cancellation, progress, boundary),
            cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        var original = live.Lines;
        var final = new List<TranscriptLine>();
        // Check the two sides independently. A good introduction must not mask a missing ending.
        foreach (var tail in boundary > 0 ? new[] { false, true } : new[] { true })
        {
            var previous = original.Where(l => (l.End > boundary) == tail).ToList();
            var part = segments.Where(s => (s.End > boundary) == tail).ToList();
            var refined = TimedText.MergeSentences(part)
                .Select(s => new TranscriptLine(s.Start, s.End, s.Text, language, TimeSpan.Zero)).ToList();
            if (previous.Count == 0 && refined.Count == 0) continue;
            if (!Choose(previous, refined).UsedFinal) return null;
            final.AddRange(refined);
        }
        if (final.Count == 0) return null;

        var path = Path.ChangeExtension(wavPath, ".txt");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllLinesAsync(temp, final.Select(line => line.ToString()), cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            File.Replace(temp, path, Path.ChangeExtension(wavPath, ".live.txt"));
            return final;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    internal static async Task<List<TimedText>> TranscribeBlocksAsync(string path,
        IReadOnlyList<(double Start, double End)> speech, string language, TranscriptionQueue queue,
        CancellationToken cancellation, IProgress<string>? progress = null, double boundary = 0)
    {
        var result = new List<TimedText>();
        var split = Math.Round(boundary * PhraseSegmenter.SampleRate) / PhraseSegmenter.SampleRate;
        foreach (var (samples, start, local) in AudioFiles.ReadBlocks(path, speech, cancellation, boundary))
        {
            cancellation.ThrowIfCancellationRequested();
            if (start > 0)
                progress?.Report($"Уточняю расшифровку с {TranscriptLine.Stamp(start)}.");
            var block = await queue.TranscribeFileAsync(samples, language, local, cancellation).ConfigureAwait(false);
            foreach (var line in block)
            {
                var from = start + line.Start;
                var to = start + line.End;
                if (start < split) to = Math.Min(to, boundary);
                else from = Math.Max(from, boundary);
                if (to > from) result.Add(line with { Start = from, End = to });
            }
        }
        return result;
    }
}

/// <summary>
/// Single worker that recognizes phrases from all streams in arrival order. One model instance is shared,
/// so several apps can be transcribed at once as long as the total speech fits the model's speed.
/// </summary>
public sealed class TranscriptionQueue : IAsyncDisposable
{
    private readonly IPhraseRecognizer _recognizer;
    private readonly Channel<object> _jobs = Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private int _pending;

    /// <summary>
    /// How much text of the previous phrase is passed to Whisper as context. Off by default: on the test set it did
    /// not improve WER (ru −0.8, en +0.9 points) and made Whisper loop more often on laughter.
    /// </summary>
    public int PromptChars { get; init; }

    // Whisper always works on a 30 s window: a one second phrase takes as long as half a minute of speech, about 3 s
    // on an integrated GPU and much more when Windows is short of memory. Phrases that piled up meanwhile are
    // recognized in one call, otherwise the text falls behind the speech without limit.
    internal const int JoinedSamples = PhraseSegmenter.SampleRate * 28;
    internal const int JoinGap = PhraseSegmenter.SampleRate / 2;

    public TranscriptionQueue(IPhraseRecognizer recognizer)
    {
        _recognizer = recognizer;
        _worker = Task.Run(WorkAsync);
    }

    public string Backend => _recognizer.Backend;

    /// <summary>Phrases waiting or being recognized, across all streams.</summary>
    public int Pending => Volatile.Read(ref _pending);

    internal void Enqueue(LiveTranscriber stream, Phrase phrase)
    {
        Interlocked.Increment(ref _pending);
        if (!_jobs.Writer.TryWrite(new Job(stream, phrase, Stopwatch.GetTimestamp())))
        {
            Interlocked.Decrement(ref _pending);
            stream.Done(); // queue is shut down
        }
    }

    /// <summary>
    /// Final pass: one block through the same worker so the GPU never runs two jobs.
    /// Segments outside <paramref name="speech"/> (where the live VAD heard no voice) are dropped: that is where
    /// Whisper invents text on long silences.
    /// </summary>
    public Task<IReadOnlyList<TimedText>> TranscribeFileAsync(float[] samples16k, string language,
                                                             IReadOnlyList<(double Start, double End)>? speech = null,
                                                             CancellationToken cancellation = default)
    {
        var done = new TaskCompletionSource<IReadOnlyList<TimedText>>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Increment(ref _pending);
        if (!_jobs.Writer.TryWrite(new FileJob(samples16k, language, speech, done, cancellation)))
        {
            Interlocked.Decrement(ref _pending);
            done.SetException(new ObjectDisposedException(nameof(TranscriptionQueue)));
        }
        return done.Task;
    }

    /// <summary>Keeps segments that overlap heard speech by at least 0.2 s (or a quarter of their length).</summary>
    public static IReadOnlyList<TimedText> KeepSpeech(IReadOnlyList<TimedText> segments,
                                                      IReadOnlyList<(double Start, double End)>? speech)
    {
        if (speech is null) return segments;
        return segments.Where(s =>
        {
            var overlap = speech.Sum(p => Math.Max(0, Math.Min(s.End, p.End) - Math.Max(s.Start, p.Start)));
            return overlap >= Math.Min(0.2, (s.End - s.Start) / 4);
        }).ToList();
    }

    private async Task WorkAsync()
    {
        await foreach (var item in _jobs.Reader.ReadAllAsync())
        {
            if (item is FileJob file)
            {
                try
                {
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, file.Cancellation);
                    stop.Token.ThrowIfCancellationRequested();
                    var segments = await _recognizer.TranscribeAsync(file.Samples, file.Language, stop.Token);
                    stop.Token.ThrowIfCancellationRequested();
                    file.Done.SetResult(KeepSpeech(segments, file.Speech));
                }
                catch (OperationCanceledException error) { file.Done.TrySetCanceled(error.CancellationToken); }
                catch (Exception error) { file.Done.TrySetException(error); }
                finally { Interlocked.Decrement(ref _pending); }
                continue;
            }
            var jobs = TakeWaiting((Job)item);
            var joined = jobs.Count > 1 ? await RecognizeJoinedAsync(jobs) : null;
            for (var i = 0; i < jobs.Count; i++)
            {
                var job = jobs[i];
                try
                {
                    if (_stop.IsCancellationRequested) continue;
                    if (joined is null) job.Stream.Deliver(await RecognizeAsync(job));
                    else foreach (var line in joined.Where(line => line.First == i)) job.Stream.Deliver(line.Line);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
                catch (Exception error)
                {
                    job.Stream.Fail(error);
                }
                finally
                {
                    Interlocked.Decrement(ref _pending);
                    job.Stream.Done();
                }
            }
        }
    }

    private async Task<TranscriptLine> RecognizeAsync(Job job)
    {
        var prompt = PromptChars > 0 ? job.Stream.Context : string.Empty;
        var result = await _recognizer.RecognizeAsync(job.Phrase.Samples, job.Stream.Language,
                                                      prompt.Length > 0 ? prompt : null, _stop.Token);
        return new(job.Phrase.StartSeconds, job.Phrase.EndSeconds, result.Text, result.Language,
                   Stopwatch.GetElapsedTime(job.Queued));
    }

    /// <summary>
    /// The phrase and those of the same stream waiting right behind it, as many as fit one Whisper window.
    /// With "auto" every phrase stays separate: Whisper picks one language per call and garbles the other one.
    /// </summary>
    private List<Job> TakeWaiting(Job first)
    {
        var jobs = new List<Job> { first };
        if (PromptChars > 0 || string.IsNullOrEmpty(first.Stream.Language) || first.Stream.Language == "auto") return jobs;
        var length = first.Phrase.Samples.Length;
        while (_jobs.Reader.TryPeek(out var next) && next is Job job && job.Stream == first.Stream &&
               (length += JoinGap + job.Phrase.Samples.Length) <= JoinedSamples && _jobs.Reader.TryRead(out _))
            jobs.Add(job);
        return jobs;
    }

    /// <summary>
    /// Recognizes the phrases in one call and puts the lines back on the recording timeline. A line starts and ends
    /// with a phrase, <c>First</c> is the index of the phrase it starts with. Null means: recognize them one by one.
    /// </summary>
    private async Task<List<(int First, TranscriptLine Line)>?> RecognizeJoinedAsync(List<Job> jobs)
    {
        var samples = new float[jobs.Sum(job => job.Phrase.Samples.Length) + JoinGap * (jobs.Count - 1)];
        var spans = new (double Start, double End)[jobs.Count];
        for (int i = 0, offset = 0; i < jobs.Count; i++)
        {
            var phrase = jobs[i].Phrase.Samples;
            phrase.CopyTo(samples, offset);
            spans[i] = (offset / (double)PhraseSegmenter.SampleRate, (offset + phrase.Length) / (double)PhraseSegmenter.SampleRate);
            offset += phrase.Length + JoinGap;
        }
        var language = jobs[0].Stream.Language;
        IReadOnlyList<TimedText> segments;
        try { segments = await _recognizer.TranscribeAsync(samples, language, _stop.Token); }
        catch (Exception) { return null; } // one phrase that breaks the worker must not take the others with it
        if (segments.Count == 0) return null;

        var lines = new List<(int First, TranscriptLine Line)>();
        var last = -1;
        foreach (var segment in segments)
        {
            // Segments meet somewhere in the pause, and a phrase begins with up to 0.3 s of it: a slight overlap does not count.
            var enough = Math.Min(0.5, (segment.End - segment.Start) / 4);
            bool Covers((double Start, double End) span) =>
                Math.Min(segment.End, span.End) - Math.Max(segment.Start, span.Start) >= enough;
            var from = Array.FindIndex(spans, Covers);
            var to = Array.FindLastIndex(spans, Covers);
            if (from < 0) from = to = Math.Max(0, Array.FindLastIndex(spans, span => span.Start <= segment.Start));
            from = Math.Max(from, last);
            to = Math.Max(to, from);
            if (from == last)
            {
                var (first, line) = lines[^1];
                lines[^1] = (first, line with { End = jobs[to].Phrase.EndSeconds, Text = line.Text + " " + segment.Text });
            }
            else
                lines.Add((from, new(jobs[from].Phrase.StartSeconds, jobs[to].Phrase.EndSeconds, segment.Text, language,
                                     Stopwatch.GetElapsedTime(jobs[from].Queued))));
            last = to;
        }
        return lines;
    }

    /// <summary>Stops after the current phrase; phrases still queued are dropped.</summary>
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _jobs.Writer.TryComplete();
        await _worker.ConfigureAwait(false);
        _recognizer.Dispose();
    }

    private sealed record Job(LiveTranscriber Stream, Phrase Phrase, long Queued);

    private sealed record FileJob(float[] Samples, string Language, IReadOnlyList<(double Start, double End)>? Speech,
                                  TaskCompletionSource<IReadOnlyList<TimedText>> Done, CancellationToken Cancellation);
}

/// <summary>
/// Live transcription of one recorded stream: recorder audio → VAD phrases → shared queue → lines.
/// <see cref="OnSamples"/> is safe to call from the capture thread: it only copies the block.
/// </summary>
public sealed class LiveTranscriber : IAsyncDisposable
{
    private readonly TranscriptionQueue _queue;
    private readonly StreamSegmenter _segmenter;
    // With Recent the request only reads the end of the recording and does not move the mark.
    private readonly record struct Input(float[]? Audio, TaskCompletionSource<TranscriptSlice>? Mark, double? Recent = null);
    private readonly Channel<Input> _audio = Channel.CreateUnbounded<Input>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _segmenting;
    private Exception? _segmentationFailure;
    private Exception? _recognitionFailure;
    private readonly StreamWriter? _file;
    private readonly object _lock = new();
    private readonly StringBuilder _context = new();
    private readonly TranscriptTimeline _timeline = new();
    private int _inFlight;
    private TaskCompletionSource _idle = NewIdle(completed: true);

    public LiveTranscriber(TranscriptionQueue queue, IVoiceDetector vad, int sampleRate, int channels,
                           string language, string? transcriptPath = null, SegmenterOptions? options = null)
    {
        _queue = queue;
        Language = language;
        _segmenter = new StreamSegmenter(sampleRate, channels, vad, options);
        if (transcriptPath is not null)
            _file = new StreamWriter(transcriptPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        _segmenting = Task.Run(SegmentAsync);
    }

    /// <summary>"ru", "en" or "auto". Can be changed while recording; applies to the next phrase.</summary>
    public string Language { get; set; }

    /// <summary>Raised on the recognition thread for every non-empty line.</summary>
    public event Action<TranscriptLine>? LineRecognized;
    public event Action<Exception>? Failed;

    public IReadOnlyList<TranscriptLine> Lines { get { lock (_lock) return _timeline.Snapshot(); } }
    public double LastBoundary { get { lock (_lock) return _timeline.Boundary; } }

    internal string Context { get { lock (_lock) return _context.ToString(); } }

    public void OnSamples(ReadOnlySpan<float> interleaved)
    {
        if (!_audio.Reader.Completion.IsCompleted) _audio.Writer.TryWrite(new(interleaved.ToArray(), null));
    }

    /// <summary>The channel write orders the cut with actual captured PCM, including silence, before any await.</summary>
    public Task<TranscriptSlice> MarkAsync() => SliceAsync(null);

    /// <summary>The last seconds before now, once the phrase in progress is recognized. The next mark still includes them.</summary>
    public Task<TranscriptSlice> RecentAsync(double seconds) => SliceAsync(seconds);

    private Task<TranscriptSlice> SliceAsync(double? recent)
    {
        var done = new TaskCompletionSource<TranscriptSlice>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_audio.Writer.TryWrite(new(null, done, recent)))
            done.TrySetException(new IOException("Поток распознавания уже закрыт.", _segmentationFailure));
        return done.Task;
    }

    /// <summary>Ends the stream: cuts the last phrase and waits until every phrase of this stream is recognized.</summary>
    public async Task CompleteAsync()
    {
        _audio.Writer.TryComplete();
        await _segmenting.ConfigureAwait(false);
        await WaitForPhrasesAsync().ConfigureAwait(false);
        if (_segmentationFailure is not null)
            throw new IOException("Распознавание прервалось. Расшифровка неполная.", _segmentationFailure);
    }

    private Task WaitForPhrasesAsync() { lock (_lock) return _idle.Task; }

    private async Task SegmentAsync()
    {
        TaskCompletionSource<TranscriptSlice>? current = null;
        try
        {
            await foreach (var block in _audio.Reader.ReadAllAsync())
            {
                if (block.Audio is { } audio)
                {
                    foreach (var phrase in _segmenter.Push(audio)) Submit(phrase);
                    continue;
                }
                current = block.Mark!;
                foreach (var phrase in _segmenter.FinishSection(mark: true)) Submit(phrase);
                // Later samples stay in the channel while this stream's earlier phrases finish.
                // The recorder and the WAV writer never wait for recognition.
                await WaitForPhrasesAsync().ConfigureAwait(false);
                lock (_lock)
                {
                    if (_recognitionFailure is { } failure)
                        current.TrySetException(new IOException("Не удалось распознать речь до метки.", failure));
                    else current.TrySetResult(block.Recent is { } length
                        ? _timeline.Recent(_segmenter.Position, length) : _timeline.Through(_segmenter.Position));
                }
                current = null;
            }
            foreach (var phrase in _segmenter.FinishSection(mark: false)) Submit(phrase);
        }
        catch (Exception error)
        {
            // Transcription of this stream stops; the recording and the other streams carry on.
            _segmentationFailure = error;
            _audio.Writer.TryComplete();
            current?.TrySetException(error);
            while (_audio.Reader.TryRead(out var pending)) pending.Mark?.TrySetException(error);
            Fail(error);
        }
    }

    /// <summary>Where the VAD heard speech (phrase bounds, seconds) — used to gate the final pass.</summary>
    public IReadOnlyList<(double Start, double End)> SpeechIntervals { get { lock (_lock) return _speech.ToList(); } }
    private readonly List<(double Start, double End)> _speech = [];

    private void Submit(Phrase phrase)
    {
        lock (_lock)
        {
            _speech.Add((phrase.StartSeconds, phrase.EndSeconds));
            if (_inFlight++ == 0) _idle = NewIdle(completed: false);
        }
        _queue.Enqueue(this, phrase);
    }

    internal void Deliver(TranscriptLine line)
    {
        if (string.IsNullOrWhiteSpace(line.Text)) return;
        lock (_lock)
        {
            _timeline.Add(line);
            if (_queue.PromptChars > 0)
            {
                if (_context.Length > 0) _context.Append(' ');
                _context.Append(line.Text);
                if (_context.Length > _queue.PromptChars) _context.Remove(0, _context.Length - _queue.PromptChars);
            }
            _file?.WriteLine(line.ToString());
        }
        LineRecognized?.Invoke(line);
    }

    internal void Fail(Exception error)
    {
        lock (_lock) _recognitionFailure ??= error;
        Failed?.Invoke(error);
    }

    internal void Done()
    {
        lock (_lock)
            if (--_inFlight == 0) _idle.TrySetResult();
    }

    private static TaskCompletionSource NewIdle(bool completed)
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (completed) source.SetResult();
        return source;
    }

    public async ValueTask DisposeAsync()
    {
        _audio.Writer.TryComplete();
        try { await _segmenting.ConfigureAwait(false); } catch { /* already reported */ }
        _segmenter.Dispose();
        lock (_lock) _file?.Dispose();
    }
}
