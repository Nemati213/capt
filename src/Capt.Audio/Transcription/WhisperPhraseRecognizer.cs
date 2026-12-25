using System.IO;
using System.Text;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace Capt.Audio.Transcription;

/// <summary>Text of one phrase and the language it was recognized in.</summary>
public sealed record RecognizedText(string Text, string Language);

/// <summary>Speech-to-text for single phrases. Implementations need not be thread-safe: the queue calls them one at a time.</summary>
public interface IPhraseRecognizer : IDisposable
{
    /// <summary>Human-readable backend, e.g. "Whisper large-v3-turbo · Vulkan".</summary>
    string Backend { get; }

    /// <param name="language">"ru", "en", … or "auto".</param>
    /// <param name="prompt">Text that came just before this phrase in the same stream (context), or null.</param>
    Task<RecognizedText> RecognizeAsync(float[] samples, string language, string? prompt, CancellationToken cancellation = default);

    /// <summary>One final-pass block with timestamps relative to its start.</summary>
    Task<IReadOnlyList<TimedText>> TranscribeAsync(float[] samples, string language, CancellationToken cancellation = default);
}

/// <summary>A piece of text and where it is in the audio, in seconds.</summary>
public sealed record TimedText(double Start, double End, string Text)
{
    /// <summary>
    /// Whisper splits long audio into segments by length, often mid-sentence ("…meaning to our" / "lives.").
    /// Joins neighbours into whole sentences; a pause of <paramref name="maxGap"/> s or a line longer than
    /// <paramref name="maxSeconds"/> s also closes a line, so nothing grows without bound.
    /// </summary>
    public static List<TimedText> MergeSentences(IReadOnlyList<TimedText> segments, double maxGap = 1.5, double maxSeconds = 30)
    {
        var lines = new List<TimedText>();
        TimedText? open = null;
        foreach (var segment in segments)
        {
            if (open is not null && (segment.Start - open.End > maxGap || segment.End - open.Start > maxSeconds))
            {
                lines.Add(open);
                open = null;
            }
            open = open is null ? segment : open with { End = segment.End, Text = open.Text + " " + segment.Text };
            if (EndsSentence(open.Text))
            {
                lines.Add(open);
                open = null;
            }
        }
        if (open is not null) lines.Add(open);
        return lines;
    }

    private static bool EndsSentence(string text) =>
        text.TrimEnd().TrimEnd('"', '»', '”', ')', '\'') is { Length: > 0 } t && t[^1] is '.' or '?' or '!' or '…';
}

public sealed record WhisperModels(string TurboPath, string SmallPath);

/// <summary>
/// Whisper through whisper.cpp (Whisper.net). Prefers large-v3-turbo on the GPU via Vulkan; when Vulkan is not
/// available it falls back to the small model on the CPU, because turbo on this class of CPU is slower than real time.
/// </summary>
public sealed class WhisperPhraseRecognizer : IPhraseRecognizer
{
    private static readonly object LoadLock = new();
    private readonly WhisperFactory _factory;
    private readonly int _threads;

    /// <summary>
    /// Shrink Whisper's 30 s window to the phrase length: 2–3× faster on short phrases, but measured on the test set
    /// it made WER 1.5–2× worse (ru 9.3 → 18.6 %, en 13.8 → 22.5 %), so it is off by default.
    /// A fixed shorter window is worse too. On 216 live Russian phrases it added made-up words, mostly at the end:
    /// 3.5 % wrong words with the full window, 4.3 % with 1280 of 1500 positions, 7.5 % with 1024.
    /// </summary>
    public bool UseAudioContext { get; set; }

    /// <summary>Segments Whisper itself rates as probably not speech are dropped.</summary>
    public float NoSpeechThreshold { get; set; } = 0.8f;

    public string Backend { get; }
    public bool OnGpu { get; }

    private WhisperPhraseRecognizer(WhisperFactory factory, string backend, bool onGpu)
    {
        _factory = factory;
        Backend = backend;
        OnGpu = onGpu;
        _threads = Math.Max(1, Environment.ProcessorCount / 2);
    }

    /// <summary>
    /// Loads the best available backend. The native library is chosen once per process (whisper.cpp limitation),
    /// so the first call decides: Vulkan if the driver works, otherwise the CPU build.
    /// </summary>
    public static WhisperPhraseRecognizer Load(WhisperModels models, bool preferGpu = true)
    {
        lock (LoadLock)
        {
            if (RuntimeOptions.LoadedLibrary is null)
                RuntimeOptions.RuntimeLibraryOrder = preferGpu
                    ? [RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu]
                    : [RuntimeLibrary.Cpu];

            if (preferGpu && File.Exists(models.TurboPath))
            {
                var factory = WhisperFactory.FromPath(models.TurboPath, new WhisperFactoryOptions { UseGpu = true });
                Warm(factory);
                if (RuntimeOptions.LoadedLibrary == RuntimeLibrary.Vulkan)
                    return new WhisperPhraseRecognizer(factory, "Whisper large-v3-turbo · видеокарта (Vulkan)", onGpu: true);
                factory.Dispose(); // the Vulkan build did not load: turbo on the CPU would lag behind
            }
            if (!File.Exists(models.SmallPath))
                throw new FileNotFoundException("Whisper model not found", models.SmallPath);
            var cpu = WhisperFactory.FromPath(models.SmallPath, new WhisperFactoryOptions { UseGpu = false });
            Warm(cpu);
            return new WhisperPhraseRecognizer(cpu, "Whisper small · процессор", onGpu: false);
        }
    }

    private static void Warm(WhisperFactory factory)
    {
        // Forces the native library and the model to load now, not on the first phrase.
        using var processor = factory.CreateBuilder().WithLanguage("en").Build();
        processor.Process(new float[16000]); // synchronous; the (empty) result is not needed
    }

    // One processor per language, reused for every phrase. Each processor owns a whisper.cpp state with its own GPU
    // buffers; building one per phrase made the Vulkan backend fail an allocation (GGML_ASSERT d_Qx != nullptr) after
    // a few dozen phrases, which aborts the whole process.
    private readonly Dictionary<string, WhisperProcessor> _processors = new();

    public async Task<RecognizedText> RecognizeAsync(float[] samples, string language, string? prompt,
                                                     CancellationToken cancellation = default)
    {
        language = string.IsNullOrEmpty(language) ? "auto" : language;
        var seconds = samples.Length / (double)PhraseSegmenter.SampleRate;
        var perCall = !string.IsNullOrWhiteSpace(prompt) || (UseAudioContext && seconds < 29);

        WhisperProcessor processor;
        if (perCall)
        {
            // Opt-in experiments that change per phrase need their own processor (and their own GPU state).
            var builder = _factory.CreateBuilder().WithLanguage(language).WithThreads(_threads);
            if (!string.IsNullOrWhiteSpace(prompt)) builder = builder.WithPrompt(prompt);
            if (UseAudioContext && seconds < 29)
                builder = builder.WithAudioContextSize(Math.Min(1500, (int)Math.Ceiling((seconds + 1) / 30 * 1500)));
            processor = builder.Build();
        }
        else if (!_processors.TryGetValue(language, out processor!))
            _processors[language] = processor = _factory.CreateBuilder().WithLanguage(language).WithThreads(_threads).Build();

        try
        {
            var text = new StringBuilder();
            var detected = language;
            await foreach (var segment in processor.ProcessAsync(samples, cancellation))
            {
                if (segment.NoSpeechProbability >= NoSpeechThreshold) continue;
                text.Append(segment.Text);
                if (!string.IsNullOrEmpty(segment.Language)) detected = segment.Language;
            }
            return new RecognizedText(TranscriptFilter.Clean(text.ToString(), seconds), detected);
        }
        finally
        {
            if (perCall) processor.Dispose();
        }
    }

    public async Task<IReadOnlyList<TimedText>> TranscribeAsync(float[] samples, string language,
                                                                CancellationToken cancellation = default)
    {
        language = string.IsNullOrEmpty(language) ? "auto" : language;
        if (!_processors.TryGetValue(language, out var processor))
            _processors[language] = processor = _factory.CreateBuilder().WithLanguage(language).WithThreads(_threads).Build();
        var result = new List<TimedText>();
        await foreach (var segment in processor.ProcessAsync(samples, cancellation))
        {
            if (segment.NoSpeechProbability >= NoSpeechThreshold) continue;
            var text = TranscriptFilter.Clean(segment.Text, (segment.End - segment.Start).TotalSeconds);
            if (text.Length > 0) result.Add(new TimedText(segment.Start.TotalSeconds, segment.End.TotalSeconds, text));
        }
        return result;
    }

    public void Dispose()
    {
        // DisposeAsync waits for a phrase still being processed (e.g. after cancellation); Dispose would throw.
        foreach (var processor in _processors.Values) processor.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _processors.Clear();
        _factory.Dispose();
    }
}

/// <summary>Removes what Whisper produces from non-speech: annotations and well-known hallucinated phrases.</summary>
public static class TranscriptFilter
{
    // Whisper was trained on subtitles; on silence, music or noise it tends to "hear" their credits.
    private static readonly string[] Hallucinations =
    [
        "продолжение следует", "субтитры сделал", "субтитры создавал", "субтитры делал", "редактор субтитров",
        "корректор а.кулакова", "спасибо за просмотр", "подписывайтесь на канал", "ставьте лайки",
        "thanks for watching", "thank you for watching", "subtitles by", "amara.org", "please subscribe",
        "like and subscribe",
    ];

    // Only matched in capitals, the way Whisper writes them, so a real one-word answer "песня" survives.
    private static readonly HashSet<string> Annotations = new(StringComparer.Ordinal)
    {
        "ПЕСНЯ", "МУЗЫКА", "МУЗЫКАЛЬНАЯ ЗАСТАВКА", "ВЕСЕЛАЯ МУЗЫКА", "СПОКОЙНАЯ МУЗЫКА", "ТРЕВОЖНАЯ МУЗЫКА",
        "АПЛОДИСМЕНТЫ", "СМЕХ", "ТИШИНА", "ШУМ", "ПОЮТ",
        "MUSIC", "SONG", "SINGING", "APPLAUSE", "LAUGHTER", "SILENCE", "NOISE", "INAUDIBLE",
    };

    /// <summary>Nobody speaks faster than this; more words than that in a phrase means Whisper is looping.</summary>
    public const double MaxWordsPerSecond = 6.0;

    /// <param name="seconds">Length of the audio the text came from; 0 skips the length check.</param>
    public static string Clean(string text, double seconds = 0)
    {
        // [Music], (laughter), *applause*, ♪ … ♪
        var cleaned = System.Text.RegularExpressions.Regex.Replace(text, @"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*|♪+", " ");
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s+", " ").Trim();
        if (!cleaned.Any(char.IsLetterOrDigit)) return "";
        // Non-speech markers Whisper writes without brackets, in capitals: "ПЕСНЯ", "МУЗЫКА", "MUSIC"…
        var bare = cleaned.Trim('.', ',', '!', '?', '…', ' ', '-', '—', '"', '«', '»');
        if (bare.Length > 0 && bare == bare.ToUpperInvariant() && Annotations.Contains(bare)) return "";
        var lower = cleaned.ToLowerInvariant();
        // Only a whole-phrase hallucination is dropped; a real sentence that merely contains the words stays.
        foreach (var phrase in Hallucinations)
            if (lower.Contains(phrase) && lower.Length <= phrase.Length + 25) return "";

        var words = CollapseRepeats(cleaned.Split(' '));
        if (seconds > 0)
        {
            var limit = (int)Math.Ceiling(seconds * MaxWordsPerSecond) + 3;
            if (words.Count > limit) words = words.Take(limit).ToList();
        }
        return string.Join(' ', words);
    }

    /// <summary>
    /// Whisper's typical failure on laughter or music is a loop: the same words over and over.
    /// Any run of 1–12 words repeated three or more times in a row is kept once.
    /// </summary>
    public static List<string> CollapseRepeats(IReadOnlyList<string> words)
    {
        static string Key(string word) => new(word.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        var keys = words.Select(Key).ToList();
        var result = new List<string>();
        var resultKeys = new List<string>();
        var i = 0;
        while (i < words.Count)
        {
            var skipped = false;
            for (var n = 1; n <= 12 && i + 3 * n <= words.Count; n++)
            {
                var repeats = 1;
                while (i + (repeats + 1) * n <= words.Count &&
                       Enumerable.Range(0, n).All(k => keys[i + k] == keys[i + repeats * n + k]))
                    repeats++;
                if (repeats < 3) continue;
                for (var k = 0; k < n; k++) { result.Add(words[i + k]); resultKeys.Add(keys[i + k]); }
                i += repeats * n;
                skipped = true;
                break;
            }
            if (skipped) continue;
            result.Add(words[i]);
            resultKeys.Add(keys[i]);
            i++;
        }
        return result;
    }
}
