using Capt.Audio.Transcription;

namespace Capt.Audio.Tests;

public class TranscriptFilterTests
{
    [Theory]
    [InlineData("ПЕСНЯ")]
    [InlineData("МУЗЫКА.")]
    [InlineData(" MUSIC ")]
    [InlineData("АПЛОДИСМЕНТЫ")]
    [InlineData("Продолжение следует...")]
    [InlineData("Субтитры сделал DimaTorzok")]
    [InlineData(" Thanks for watching! ")]
    [InlineData("[Music]")]
    [InlineData("(смех) ♪♪")]
    [InlineData("...")]
    public void HallucinationsAndAnnotationsBecomeEmpty(string text) => Assert.Equal("", TranscriptFilter.Clean(text));

    [Fact]
    public void RealSentenceMentioningTheWordsIsKept()
    {
        const string text = "Продолжение следует обсуждать на следующей неделе, когда вернётся директор.";
        Assert.Equal(text, TranscriptFilter.Clean(text));
    }

    [Fact]
    public void LowercaseWordThatLooksLikeAnAnnotationIsSpeech()
    {
        Assert.Equal("Песня.", TranscriptFilter.Clean("Песня."));
        Assert.Equal("Это песня про лето", TranscriptFilter.Clean("Это песня про лето"));
    }

    [Fact]
    public void FinalPassThatLostMostWordsKeepsTheLiveText()
    {
        TranscriptLine L(string text) => new(0, 1, text, "ru", TimeSpan.Zero);
        var live = new[] { L("раз два три четыре"), L("пять шесть семь восемь") };

        var (kept, usedFinal) = FinalPass.Choose(live, [L("три")]);
        Assert.False(usedFinal);
        Assert.Same(live, kept);

        Assert.True(FinalPass.Choose(live, [L("раз два три четыре пять шесть")]).UsedFinal);
        Assert.False(FinalPass.Choose([L("да")], []).UsedFinal);
    }

    [Fact]
    public void AnnotationsAreRemovedFromInsideText()
    {
        Assert.Equal("So he said hello.", TranscriptFilter.Clean("So he said (Laughter) hello. [Applause]"));
    }

    [Fact]
    public void LoopsAreCollapsed()
    {
        var looping = "And the third boy said, Frank sent this. " +
                      string.Concat(Enumerable.Repeat("And the second boy said, I'll show you. ", 5));
        Assert.Equal("And the third boy said, Frank sent this. And the second boy said, I'll show you.",
                     TranscriptFilter.Clean(looping));
        Assert.Equal("да", TranscriptFilter.Clean("да да да да да да"));
    }

    [Fact]
    public void SegmentsAreJoinedIntoWholeSentences()
    {
        var merged = TimedText.MergeSentences(
        [
            new(0.0, 5.1, "is that connection is why we're here. It's what gives purpose and meaning to our"),
            new(5.1, 9.1, "lives. This is what it's all about."),
            new(9.2, 12.5, "Вы знаете,"),
            new(12.5, 14.0, "что?"),
            new(20.0, 22.0, "after a long pause"),
            new(22.1, 23.0, "it goes on"),
        ]);
        Assert.Equal(
        [
            "is that connection is why we're here. It's what gives purpose and meaning to our lives. This is what it's all about.",
            "Вы знаете, что?",
            "after a long pause it goes on",
        ], merged.Select(m => m.Text));
        Assert.Equal((0.0, 9.1), (merged[0].Start, merged[0].End));
        Assert.Equal((9.2, 14.0), (merged[1].Start, merged[1].End));
    }

    [Fact]
    public void LongRunWithoutPunctuationStillBreaks()
    {
        var segments = Enumerable.Range(0, 20).Select(i => new TimedText(i * 4, i * 4 + 4, "words without end")).ToList();
        var merged = TimedText.MergeSentences(segments);
        Assert.All(merged, m => Assert.True(m.End - m.Start <= 32));
        Assert.True(merged.Count >= 3);
    }

    [Fact]
    public void TwoRepeatsAreNormalSpeechAndKept()
    {
        Assert.Equal("нет, нет, я не про это", TranscriptFilter.Clean("нет, нет, я не про это"));
    }

    [Fact]
    public void TextLongerThanSpeakableIsCut()
    {
        var words = string.Join(' ', Enumerable.Range(0, 100).Select(i => "w" + i));
        // 2 s of audio: at most 2 * 6 + 3 = 15 words.
        Assert.Equal(15, TranscriptFilter.Clean(words, seconds: 2).Split(' ').Length);
        Assert.Equal(100, TranscriptFilter.Clean(words).Split(' ').Length);
    }

    [Fact]
    public void MadeUpSegmentAfterThePhraseIsDropped()
    {
        Assert.Equal("Решите задачи из методички.",
                     TranscriptFilter.CleanSegments([" Решите задачи из методички.", " Продолжение следует..."], seconds: 11.8));
        Assert.Equal("", TranscriptFilter.CleanSegments([" Продолжение следует...", " [Music]"]));
        Assert.Equal("", TranscriptFilter.CleanSegments([]));
    }

    [Fact]
    public void SegmentsOfOnePhraseAreJoinedAndCleanedTogether()
    {
        Assert.Equal("Продолжение следует обсуждать на следующей неделе, когда вернётся директор.",
                     TranscriptFilter.CleanSegments([" Продолжение следует обсуждать на следующей неделе,", " когда вернётся директор."]));
        // The loop and the length limit are only visible across the segments.
        Assert.Equal("да", TranscriptFilter.CleanSegments([" да да", " да да"]));
        var words = Enumerable.Range(0, 100).Select(i => " w" + i);
        Assert.Equal(15, TranscriptFilter.CleanSegments(words, seconds: 2).Split(' ').Length);
    }
}

public class LiveWindowTests
{
    [Fact]
    public void LongestLivePhraseGetsTheShortWindow()
    {
        var options = new SegmenterOptions();
        var longest = options.PrePad + options.MaxPhrase + options.PostPad;
        Assert.Equal(1024, WhisperPhraseRecognizer.LiveWindow(longest, onGpu: true));
        Assert.Equal(1024, WhisperPhraseRecognizer.LiveWindow(options.MinPhrase, onGpu: true));
    }

    [Fact]
    public void LongAudioAndTheSmallModelKeepTheFullWindow()
    {
        Assert.Equal(0, WhisperPhraseRecognizer.LiveWindow(28, onGpu: true));
        Assert.Equal(0, WhisperPhraseRecognizer.LiveWindow(3, onGpu: false));
    }
}

public class LiveTranscriptionTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private sealed class BrokenVad : IVoiceDetector
    {
        public float Probability(float[] frame) => throw new InvalidOperationException("VAD unavailable");
        public void Reset() { }
        public void Dispose() { }
    }

    [Fact]
    public async Task FatalDetectorErrorClosesInputAndRejectsAnIncompleteTranscript()
    {
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var queue = new TranscriptionQueue(new FakeRecognizer());
        await using var live = new LiveTranscriber(queue, new BrokenVad(), 16000, 1, "ru");
        live.Failed += error => failed.TrySetResult(error);
        var block = new float[PhraseSegmenter.FrameSize];
        live.OnSamples(block);
        var error = await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // The independent WAV recorder can keep calling this until the user stops.
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) live.OnSamples(block);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 65536);
        var failure = await Assert.ThrowsAsync<IOException>(() => live.CompleteAsync());
        Assert.Same(error, failure.InnerException);
        Assert.Empty(live.Lines);
    }

    [Theory]
    [InlineData(16000, 1)]
    [InlineData(48000, 2)]
    public async Task MarkUsesCapturedSamplesAndWaitsForOnlyTheEarlierSpeech(int rate, int channels)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeRecognizer { Gate = gate.Task };
        await using var queue = new TranscriptionQueue(fake);
        await using var live = new LiveTranscriber(queue, new LoudnessVad(), rate, channels, "ru");
        var samples = Enumerable.Repeat(0.3f, (rate + rate / 100) * channels).ToArray();
        live.OnSamples(samples);
        var first = live.MarkAsync();
        var repeat = live.MarkAsync();
        live.OnSamples(samples);
        var second = live.MarkAsync();
        live.OnSamples(samples);
        var stop = live.CompleteAsync();
        Assert.False(first.IsCompleted);
        gate.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        var before = await first;
        var after = await second;
        Assert.Equal(1.01, before.End, 7);
        Assert.Equal(before.End, after.Start);
        Assert.Equal(2.02, after.End, 7);
        Assert.Equal("phrase 1", Assert.Single(before.Lines).Text);
        Assert.Empty((await repeat).Lines);
        Assert.Equal("phrase 2", Assert.Single(after.Lines).Text);
        Assert.Equal(3, live.Lines.Count);
        Assert.Equal(1.01, live.Lines[0].End, 7);
        Assert.Equal(1.01, live.Lines[1].Start, 7);
        Assert.Equal(2.02, live.Lines[2].Start, 7);
        Assert.Equal(3.03, live.Lines[2].End, 7);
        Assert.All(fake.Calls, call => Assert.Equal(16160, call.Samples));
        await Assert.ThrowsAsync<IOException>(() => live.MarkAsync());
    }

    [Fact]
    public async Task RecentWaitsForThePhraseInProgressAndLeavesTheMark()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var queue = new TranscriptionQueue(new FakeRecognizer { Gate = gate.Task });
        await using var live = new LiveTranscriber(queue, new LoudnessVad(), 16000, 1, "ru");
        void Speak() => live.OnSamples(Enumerable.Repeat(.3f, 16000).ToArray());
        Speak();
        var first = live.MarkAsync();
        Speak();
        var all = live.RecentAsync(120);
        Speak();
        var last = live.RecentAsync(0.5);
        var second = live.MarkAsync();
        Assert.False(all.IsCompleted);
        gate.SetResult();
        Assert.Equal("phrase 1", Assert.Single((await first).Lines).Text);
        Assert.Equal(["phrase 1", "phrase 2"], (await all).Lines.Select(l => l.Text));
        Assert.Equal((0, 2), ((await all).Start, (await all).End));
        Assert.Equal("phrase 3", Assert.Single((await last).Lines).Text);
        // The mark still starts right after the previous one.
        Assert.Equal(["phrase 2", "phrase 3"], (await second).Lines.Select(l => l.Text));
        Assert.Equal(1, (await second).Start);
        Assert.Empty((await live.RecentAsync(0)).Lines);
        Assert.Equal(3, live.LastBoundary);
        await live.CompleteAsync();
        await Assert.ThrowsAsync<IOException>(() => live.RecentAsync(30));
    }

    [Fact]
    public async Task DetectorFailureReleasesPendingMarkers()
    {
        await using var queue = new TranscriptionQueue(new FakeRecognizer());
        await using var live = new LiveTranscriber(queue, new BrokenVad(), 16000, 1, "ru");
        live.OnSamples(new float[160]);
        var first = live.MarkAsync();
        var second = live.MarkAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.WaitAsync(TimeSpan.FromSeconds(3)));
        await Assert.ThrowsAsync<IOException>(() => live.CompleteAsync());
        Assert.True(second.IsFaulted);
        Assert.NotNull(second.Exception);
    }

    [Fact]
    public async Task RecognitionFailureNeverReleasesAPartialSlice()
    {
        await using var queue = new TranscriptionQueue(new FakeRecognizer { Answer = _ => "throw" });
        await using var live = new LiveTranscriber(queue, new LoudnessVad(), 16000, 1, "ru");
        live.OnSamples(Enumerable.Repeat(.1f, 16000).ToArray());
        await Assert.ThrowsAsync<IOException>(() => live.MarkAsync());
        Assert.Equal(0, live.LastBoundary);
        await live.CompleteAsync();
    }

    [Fact]
    public async Task LiveStreamRetainsEveryPhraseAndMeasuresQueueLatency()
    {
        // One utterance at a time: an accelerated replay must not flood the recorder queue.
        var count = Environment.GetEnvironmentVariable("CAPT_TEST_NATIVE_WAV") == "1" ? 900 : 12;
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        using var delivered = new SemaphoreSlim(0);
        await using var queue = new TranscriptionQueue(new FakeRecognizer());
        await using var live = new LiveTranscriber(queue, new LoudnessVad(), 16000, 1, "ru");
        live.LineRecognized += _ => delivered.Release();
        var speech = Enumerable.Repeat(0.3f, 160).ToArray();
        var silence = new float[160];
        var before = process.WorkingSet64;
        for (var i = 0; i < count; i++)
        {
            for (var b = 0; b < 600; b++) live.OnSamples(b < 450 ? speech : silence);
            Assert.True(await delivered.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        await live.CompleteAsync();
        var lines = live.Lines;
        Assert.Equal(Enumerable.Range(1, count).Select(i => $"phrase {i}"), lines.Select(line => line.Text));
        Assert.InRange(lines[^1].End, count * 6 - 1.6, count * 6 - 1);
        Assert.Empty(live.Context);
        Assert.Equal(0, queue.Pending);
        var ms = lines.Select(line => line.Latency.TotalMilliseconds).Order().ToArray();
        process.Refresh();
        output.WriteLine($"Phrases {count}, queue + fake recognizer ms: median {ms[count / 2]:F2}, p95 {ms[(int)Math.Ceiling(count * .95) - 1]:F2}, max {ms[^1]:F2}");
        output.WriteLine($"Working set before {before}, after {process.WorkingSet64}, peak process {process.PeakWorkingSet64} bytes");
    }

    [Fact]
    public async Task LongRecordingUsesBoundedBlocksAndGlobalTimestamps()
    {
        const int rate = 16000, seconds = 90 * 60;
        var path = Path.Combine(Path.GetTempPath(), $"capt-lecture-{Guid.NewGuid():N}.wav");
        try
        {
            // Opt in to the recorder's 2 GB WAV when checking the release.
            var native = Environment.GetEnvironmentVariable("CAPT_TEST_NATIVE_WAV") == "1";
            var format = native ? ProcessAudioRecorder.Format : NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(rate, 1);
            using (var wav = new NAudio.Wave.WaveFileWriter(path, format))
            {
                var second = new byte[format.AverageBytesPerSecond];
                for (int i = 0; i < seconds; i++)
                {
                    System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(second).Fill(i / 8192f);
                    wav.Write(second, 0, second.Length);
                }
            }
            output.WriteLine($"WAV {format}, {new FileInfo(path).Length} bytes");
            var sizes = new List<int>();
            var fake = new FakeRecognizer
            {
                Final = (samples, language, ct) =>
                {
                    Assert.Equal(sizes.Sum() / rate / 8192f, samples[rate / 2], 5);
                    sizes.Add(samples.Length);
                    double end = samples.Length / (double)rate;
                    return Task.FromResult<IReadOnlyList<TimedText>>([new(0, 1, "начало"), new(end - 1, end, "конец")]);
                }
            };
            await using var queue = new TranscriptionQueue(fake);
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var before = process.WorkingSet64;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var lines = await FinalPass.TranscribeBlocksAsync(path, [(0, 290), (290, 310), (310, seconds)],
                "ru", queue, CancellationToken.None);
            output.WriteLine($"Final pass with fake recognizer: {clock.Elapsed.TotalSeconds:F2} s");
            process.Refresh();
            output.WriteLine($"Blocks {sizes.Count}, max {sizes.Max() * sizeof(float)} bytes, working set before {before}, peak process {process.PeakWorkingSet64} bytes");
            Assert.Equal(290 * rate, sizes[0]);
            Assert.InRange(sizes.Sum(), seconds * rate - (native ? 10 : 0), seconds * rate);
            Assert.All(sizes, size => Assert.InRange(size, 1, 300 * rate));
            Assert.Equal(2 * sizes.Count, lines.Count);
            Assert.Equal(290, lines[2].Start);
            Assert.Equal(seconds, lines[^1].End, 2);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SilentBlocksAreSkippedAndSpeechIsFilteredInLocalTime()
    {
        var path = Path.Combine(Path.GetTempPath(), $"capt-gap-{Guid.NewGuid():N}.wav");
        try
        {
            using (var wav = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(8000, 16, 1)))
            {
                var second = new byte[16000];
                for (int i = 0; i < 630; i++) wav.Write(second, 0, second.Length);
            }
            int calls = 0;
            var fake = new FakeRecognizer
            {
                Final = (samples, language, ct) =>
                {
                    calls++;
                    return Task.FromResult<IReadOnlyList<TimedText>>([new(1, 2, "а"), new(5, 6, "б")]);
                }
            };
            await using var queue = new TranscriptionQueue(fake);
            var lines = await FinalPass.TranscribeBlocksAsync(path, [(1, 2), (605, 606)], "ru", queue, CancellationToken.None);
            Assert.Equal(2, calls);
            Assert.Equal([1d, 605d], lines.Select(l => l.Start));
        }
        finally { File.Delete(path); }
    }

    /// <summary>Recognizer that answers with the phrase's start time and records what it was asked.</summary>
    private sealed class FakeRecognizer : IPhraseRecognizer
    {
        public Func<float[], string, CancellationToken, Task<IReadOnlyList<TimedText>>>? Final { get; init; }
        public List<(int Samples, string Language, string? Prompt)> Calls { get; } = [];
        public Func<int, string>? Answer { get; init; }
        public Task Gate { get; init; } = Task.CompletedTask;
        public string Backend => "fake";

        public async Task<RecognizedText> RecognizeAsync(float[] samples, string language, string? prompt, CancellationToken cancellation)
        {
            await Gate.WaitAsync(cancellation);
            await Task.Delay(5, cancellation);
            lock (Calls) Calls.Add((samples.Length, language, prompt));
            var n = Calls.Count;
            if (Answer?.Invoke(n) is { } fixedAnswer) return fixedAnswer == "throw" ? throw new InvalidOperationException("boom") : new(fixedAnswer, language);
            return new RecognizedText($"phrase {n}", language);
        }

        public Task<IReadOnlyList<TimedText>> TranscribeAsync(float[] samples, string language, CancellationToken cancellation) =>
            Final?.Invoke(samples, language, cancellation) ?? Task.FromResult<IReadOnlyList<TimedText>>(
            [
                new(0.5, 3.0, "real speech"),
                new(10.0, 14.0, "Продолжение в тишине"), // nothing was heard there
                new(19.0, 21.0, "edge of a phrase"),
            ]);

        public void Dispose() { }
    }

    /// <summary>VAD that says "speech" wherever the frame's samples are non-zero.</summary>
    private sealed class LoudnessVad : IVoiceDetector
    {
        public float Probability(float[] frame) => frame.Any(s => Math.Abs(s) > 0.01f) ? 0.95f : 0.02f;
        public void Reset() { }
        public void Dispose() { }
    }

    /// <summary>16 kHz mono script: (seconds, loud?) parts, pushed in 10 ms blocks like the recorder.</summary>
    private static void Feed(LiveTranscriber live, params (double Seconds, bool Loud)[] parts)
    {
        foreach (var (seconds, loud) in parts)
            for (var b = 0; b < (int)Math.Round(seconds * 100); b++)
                live.OnSamples(Enumerable.Repeat(loud ? 0.3f : 0f, 160).ToArray());
    }

    [Fact]
    public async Task PhrasesAreRecognizedInOrderWithTimestampsAndWrittenToFile()
    {
        var path = Path.GetTempFileName();
        try
        {
            var recognizer = new FakeRecognizer { Final = RefuseJoined };
            await using (var queue = new TranscriptionQueue(recognizer))
            {
                var live = new LiveTranscriber(queue, new LoudnessVad(), 16000, 1, "ru", path);
                Feed(live, (1, false), (3, true), (1.5, false), (3, true), (1.5, false), (2.5, true));
                await live.CompleteAsync();
                await live.DisposeAsync();

                Assert.Equal(["phrase 1", "phrase 2", "phrase 3"], live.Lines.Select(l => l.Text));
                Assert.Equal(1 - 0.3, live.Lines[0].Start, 1);
                Assert.True(live.Lines[1].Start > live.Lines[0].End);
                Assert.All(recognizer.Calls, c => Assert.Equal("ru", c.Language));
                Assert.All(recognizer.Calls, c => Assert.Null(c.Prompt)); // context prompt is off by default
            }
            var file = await File.ReadAllLinesAsync(path);
            Assert.Equal(3, file.Length);
            Assert.StartsWith("[00:00:00.7 – 00:00:04.", file[0]);
            Assert.EndsWith("] phrase 1", file[0]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task PromptCarriesThePreviousTextOfTheSameStreamOnly()
    {
        var recognizer = new FakeRecognizer();
        await using var queue = new TranscriptionQueue(recognizer) { PromptChars = 200 };
        var a = new LiveTranscriber(queue, new LoudnessVad(), 16000, 1, "ru");
        var b = new LiveTranscriber(queue, new LoudnessVad(), 16000, 1, "en");
        Feed(a, (3, true), (1.5, false), (3, true), (1.5, false));
        await a.CompleteAsync();
        Feed(b, (3, true), (1.5, false));
        await b.CompleteAsync();

        Assert.Null(recognizer.Calls[0].Prompt);
        Assert.Equal("phrase 1", recognizer.Calls[1].Prompt);
        Assert.Null(recognizer.Calls[2].Prompt);          // stream b has no history of its own
        Assert.Equal("en", recognizer.Calls[2].Language);
        await a.DisposeAsync();
        await b.DisposeAsync();
    }

    [Fact]
    public async Task EmptyResultsAreSkippedAndErrorsDoNotStopTheStream()
    {
        var recognizer = new FakeRecognizer { Answer = n => n switch { 1 => "", 2 => "throw", _ => "after the error" }, Final = RefuseJoined };
        await using var queue = new TranscriptionQueue(recognizer);
        var live = new LiveTranscriber(queue, new LoudnessVad(), 16000, 1, "ru");
        var errors = new List<Exception>();
        live.Failed += errors.Add;
        Feed(live, (3, true), (1.5, false), (3, true), (1.5, false), (3, true), (1.5, false));
        await live.CompleteAsync();

        Assert.Equal(["after the error"], live.Lines.Select(l => l.Text));
        Assert.IsType<InvalidOperationException>(Assert.Single(errors));
        await live.DisposeAsync();
    }

    /// <summary>The phrases are then recognized one by one, and this failure is not reported.</summary>
    private static Task<IReadOnlyList<TimedText>> RefuseJoined(float[] samples, string language, CancellationToken cancellation) =>
        Task.FromException<IReadOnlyList<TimedText>>(new IOException("joined call refused"));

    /// <summary>Holds the first phrase of a stream in the recognizer until the given number of phrases waits behind it.</summary>
    private static async Task PileUp(TranscriptionQueue queue, TaskCompletionSource gate, int waiting, Action feed)
    {
        feed();
        for (var i = 0; i < 500 && queue.Pending < waiting + 1; i++) await Task.Delay(10);
        Assert.Equal(waiting + 1, queue.Pending);
        gate.SetResult();
    }

    [Fact]
    public async Task WaitingPhrasesAreRecognizedTogetherAndKeepTheirPlaces()
    {
        var gate = new TaskCompletionSource();
        var joined = new List<int>();
        var recognizer = new FakeRecognizer
        {
            Gate = gate.Task,
            Final = (samples, language, _) =>
            {
                Assert.Equal("ru", language);
                joined.Add(samples.Length);
                // The gap of silence before each following phrase shows where it starts.
                var starts = new List<double> { 0 };
                for (int i = 1, quiet = 0; i < samples.Length; i++)
                {
                    if (samples[i] == 0) { quiet++; continue; }
                    if (quiet >= TranscriptionQueue.JoinGap) starts.Add(i / 16000.0);
                    quiet = 0;
                }
                Assert.Equal(3, starts.Count);
                var end = samples.Length / 16000.0;
                // The first segment runs a little into the second phrase, the second one covers two phrases.
                return Task.FromResult<IReadOnlyList<TimedText>>([new(0, starts[1] + 0.1, "вторая"), new(starts[1] + 0.1, end, "третья и четвёртая")]);
            }
        };
        await using var queue = new TranscriptionQueue(recognizer);
        var live = new LiveTranscriber(queue, new LoudnessVad(), 16000, 1, "ru");
        Feed(live, (3, true), (1.5, false));
        for (var i = 0; i < 500 && queue.Pending < 1; i++) await Task.Delay(10);
        await Task.Delay(50); // the first phrase is in the recognizer now
        await PileUp(queue, gate, 3, () => Feed(live, (3, true), (1.5, false), (3, true), (1.5, false), (3, true), (1.5, false)));
        await live.CompleteAsync();

        var speech = live.SpeechIntervals;
        Assert.Equal(4, speech.Count);
        Assert.Equal(["phrase 1", "вторая", "третья и четвёртая"], live.Lines.Select(l => l.Text));
        Assert.Equal([speech[0], speech[1], (speech[2].Start, speech[3].End)], live.Lines.Select(l => (l.Start, l.End)));
        Assert.Single(joined);
        Assert.Single(recognizer.Calls);
        Assert.Equal(0, queue.Pending);
        await live.DisposeAsync();
    }

    [Fact]
    public async Task JoinedPhrasesFitOneWhisperWindowAndNoneIsLost()
    {
        var gate = new TaskCompletionSource();
        var joined = new List<int>();
        var recognizer = new FakeRecognizer
        {
            Gate = gate.Task,
            Final = (samples, _, _) =>
            {
                joined.Add(samples.Length);
                return Task.FromResult<IReadOnlyList<TimedText>>([new(0, samples.Length / 16000.0, "часть")]);
            }
        };
        await using var queue = new TranscriptionQueue(recognizer);
        var live = new LiveTranscriber(queue, new LoudnessVad(), 16000, 1, "ru");
        Feed(live, (3, true), (1.5, false));
        for (var i = 0; i < 500 && queue.Pending < 1; i++) await Task.Delay(10);
        await Task.Delay(50);
        await PileUp(queue, gate, 9, () => Feed(live, Enumerable.Repeat(new[] { (6.0, true), (1.5, false) }, 9).SelectMany(p => p).ToArray()));
        await live.CompleteAsync();

        Assert.All(joined, length => Assert.InRange(length, 1, TranscriptionQueue.JoinedSamples));
        Assert.Equal(2, joined.Count);           // four phrases each
        Assert.Equal(2, recognizer.Calls.Count); // the first phrase and the last one, which was left alone
        Assert.All(live.SpeechIntervals, p => Assert.Contains(live.Lines, l => l.Start <= p.Start && l.End >= p.End));
        await live.DisposeAsync();
    }

    [Fact]
    public async Task PhrasesOfOtherStreamsAndOfUnknownLanguageStaySeparate()
    {
        var gate = new TaskCompletionSource();
        var recognizer = new FakeRecognizer { Gate = gate.Task, Final = (_, _, _) => throw new InvalidOperationException("must not be joined") };
        await using var queue = new TranscriptionQueue(recognizer);
        var auto = new LiveTranscriber(queue, new LoudnessVad(), 16000, 1, "auto");
        Feed(auto, (3, true), (1.5, false), (3, true), (1.5, false), (3, true), (1.5, false));
        for (var i = 0; i < 500 && queue.Pending < 3; i++) await Task.Delay(10);
        var ru = new LiveTranscriber(queue, new LoudnessVad(), 16000, 1, "ru");
        Feed(ru, (3, true), (1.5, false));
        for (var i = 0; i < 500 && queue.Pending < 4; i++) await Task.Delay(10);
        var en = new LiveTranscriber(queue, new LoudnessVad(), 16000, 1, "en");
        await PileUp(queue, gate, 4, () => Feed(en, (3, true), (1.5, false)));
        await Task.WhenAll(auto.CompleteAsync(), ru.CompleteAsync(), en.CompleteAsync());

        Assert.Equal(["auto", "auto", "auto", "ru", "en"], recognizer.Calls.Select(c => c.Language));
        Assert.Equal([3, 1, 1], new[] { auto, ru, en }.Select(l => l.Lines.Count));
        foreach (var live in new[] { auto, ru, en }) await live.DisposeAsync();
    }

    [Fact]
    public async Task FinalPassKeepsOnlySegmentsWhereSpeechWasHeard()
    {
        await using var queue = new TranscriptionQueue(new FakeRecognizer());
        var speech = new List<(double, double)> { (0.4, 3.2), (20.5, 25.0) };
        var kept = await queue.TranscribeFileAsync(new float[16000], "ru", speech);
        Assert.Equal(["real speech", "edge of a phrase"], kept.Select(s => s.Text));

        var all = await queue.TranscribeFileAsync(new float[16000], "ru");
        Assert.Equal(3, all.Count); // no VAD info: nothing is dropped
    }

    [Fact]
    public async Task CompleteReturnsAtOnceForASilentStream()
    {
        await using var queue = new TranscriptionQueue(new FakeRecognizer());
        var live = new LiveTranscriber(queue, new LoudnessVad(), 16000, 1, "auto");
        Feed(live, (5, false));
        var complete = live.CompleteAsync();
        Assert.Same(complete, await Task.WhenAny(complete, Task.Delay(5000)));
        Assert.Empty(live.Lines);
        await live.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefinementKeepsBothSidesOfMarkerSeparateOrRetainsOriginal(bool missingTail)
    {
        var dir = Directory.CreateTempSubdirectory("capt-split-");
        try
        {
            var wav = Path.Combine(dir.FullName, "sample.wav");
            var txt = Path.ChangeExtension(wav, ".txt");
            var format = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
            var audio = Enumerable.Repeat(0.1f, 48000 * 2 * 4).ToArray();
            using (var writer = new NAudio.Wave.WaveFileWriter(wav, format))
                writer.WriteSamples(audio, 0, audio.Length);
            var sizes = new List<int>();
            var fake = new FakeRecognizer
            {
                Final = (samples, _, _) =>
                {
                    sizes.Add(samples.Length);
                    return Task.FromResult<IReadOnlyList<TimedText>>(sizes.Count == 1
                        ? [new(.1, 2.2, "Начало без точки")] : missingTail ? [] : [new(0, 1.8, "окончание.")]);
                }
            };
            await using var queue = new TranscriptionQueue(fake);
            var live = new LiveTranscriber(queue, new LoudnessVad(), 48000, 2, "ru", txt);
            await using (live)
            {
                const int split = 2 * (48000 * 2 + 5);
                live.OnSamples(audio.AsSpan(0, split));
                var mark = live.MarkAsync();
                live.OnSamples(audio.AsSpan(split));
                await live.CompleteAsync();
                Assert.Single((await mark).Lines);
            }
            var saved = await FinalPass.RunAsync(wav, live, queue);
            Assert.Equal(2, sizes.Count);
            Assert.Equal(32002, sizes[0]);
            Assert.InRange(sizes.Sum(), 63990, 64000);
            Assert.Equal(missingTail, saved is null);
            var all = saved ?? live.Lines;
            Assert.Equal(2, all.Count);
            Assert.True(all[0].End <= live.LastBoundary && all[1].Start >= live.LastBoundary);
            Assert.Equal(all.Select(l => l.ToString()), File.ReadAllLines(txt));
            Assert.Equal(missingTail ? "phrase 2" : "окончание.",
                Assert.Single(TranscriptSlice.Remaining(all, live.LastBoundary)).Text);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("empty")]
    [InlineData("cancel")]
    [InlineData("failed")]
    [InlineData("locked")]
    public async Task FinalPassCommitsOnlyACompleteResult(string scenario)
    {
        var dir = Directory.CreateTempSubdirectory("capt-final-");
        try
        {
            var wav = Path.Combine(dir.FullName, "sample.wav");
            var txt = Path.ChangeExtension(wav, ".txt");
            var backup = Path.ChangeExtension(wav, ".live.txt");
            var format = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
            using (var writer = new NAudio.Wave.WaveFileWriter(wav, format))
            {
                var samples = Enumerable.Repeat(0.1f, 48000 * 2 * 3).ToArray();
                writer.WriteSamples(samples, 0, samples.Length);
            }

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fake = new FakeRecognizer
            {
                Final = async (samples, language, ct) =>
                {
                    Assert.InRange(samples.Length, 47990, 48000);
                    Assert.Equal("ru", language);
                    started.TrySetResult();
                    if (scenario == "cancel") await Task.Delay(Timeout.Infinite, ct);
                    if (scenario == "failed") throw new WorkerCrashedException("test");
                    if (scenario == "empty") return [];
                    return [new(0.2, 1, "новый"), new(1, 2, "текст."), new(9, 10, "тишина")];
                }
            };
            await using var queue = new TranscriptionQueue(fake);
            var live = new LiveTranscriber(queue, new LoudnessVad(), 16000, 1, "ru", txt);
            await using (live)
            {
                Feed(live, (3, true));
                await live.CompleteAsync();
            }
            var original = File.ReadAllText(txt);
            Assert.Contains("phrase 1", original);
            using var skip = new CancellationTokenSource();
            using var locked = scenario == "locked" ? File.Open(txt, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            var run = FinalPass.RunAsync(wav, live, queue, skip.Token);
            if (scenario == "cancel")
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await skip.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            }
            else if (scenario == "failed") await Assert.ThrowsAsync<WorkerCrashedException>(() => run);
            else if (scenario == "locked") await Assert.ThrowsAnyAsync<IOException>(() => run);
            else if (scenario == "empty") Assert.Null(await run);
            else
            {
                var result = Assert.Single((await run)!);
                Assert.Equal("новый текст.", result.Text);
                Assert.Equal(result.ToString(), File.ReadAllText(txt).TrimEnd());
                Assert.Equal(original, File.ReadAllText(backup));
            }
            if (scenario != "success")
            {
                Assert.Equal(original, File.ReadAllText(txt));
                Assert.False(File.Exists(backup));
            }
            Assert.Empty(dir.GetFiles("*.tmp"));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

}
