namespace Capt.Audio.Transcription;

/// <summary>One phrase cut from a stream: 16 kHz mono samples and its place on the recording timeline.</summary>
public sealed record Phrase(double StartSeconds, double EndSeconds, float[] Samples)
{
    public double Duration => EndSeconds - StartSeconds;
}

/// <summary>Tuning of <see cref="PhraseSegmenter"/>. Durations are in seconds.</summary>
public sealed record SegmenterOptions
{
    /// <summary>Speech probability that starts a phrase.</summary>
    public float StartThreshold { get; init; } = 0.5f;
    /// <summary>Below this the frame counts as a pause (hysteresis: lower than StartThreshold).</summary>
    public float EndThreshold { get; init; } = 0.35f;
    /// <summary>Speech must last this long before a phrase starts (filters clicks and short noises).</summary>
    public double MinSpeech { get; init; } = 0.25;
    /// <summary>A pause this long ends the phrase.</summary>
    public double EndSilence { get; init; } = 0.6;
    /// <summary>
    /// A phrase with less speech than this needs a longer pause (<see cref="ShortPhraseEndSilence"/>) to end, so short
    /// bursts broken by laughter or hesitation join their neighbour instead of reaching Whisper without context.
    /// </summary>
    public double ShortPhrase { get; init; } = 2.0;
    public double ShortPhraseEndSilence { get; init; } = 1.2;
    /// <summary>Audio kept before the detected speech start and after its end, so word edges are not clipped.</summary>
    public double PrePad { get; init; } = 0.3;
    public double PostPad { get; init; } = 0.2;
    /// <summary>Shorter phrases get extra surrounding audio up to this length (Whisper does poorly on tiny clips).</summary>
    public double MinPhrase { get; init; } = 1.0;
    /// <summary>
    /// A phrase without pauses is cut at its quietest point within the last <see cref="CutSearch"/> seconds.
    /// 10 s rather than 20: on continuous speech the text arrives ~0.7 s sooner (median lag 6.4 → 5.7 s on the
    /// test broadcast) with the same WER (ru 10.1 → 10.5 %, en 12.9 → 13.1 %, within noise).
    /// </summary>
    public double MaxPhrase { get; init; } = 10.0;
    public double CutSearch { get; init; } = 5.0;
}

/// <summary>
/// Turns a stream of 32 ms frames with speech probabilities into phrases, cut at pauses.
/// Pure logic: frames and probabilities come from outside, so it can be tested without audio or a model.
/// </summary>
public sealed class PhraseSegmenter
{
    public const int SampleRate = 16000;
    public const int FrameSize = 512; // 32 ms, what Silero VAD expects at 16 kHz
    private const double FrameSeconds = (double)FrameSize / SampleRate;

    private readonly SegmenterOptions _options;
    private readonly int _minSpeechFrames, _endSilenceFrames, _prePadFrames, _postPadFrames, _minPhraseFrames,
                         _maxPhraseFrames, _cutSearchFrames, _prerollLimit, _shortPhraseFrames, _shortEndSilenceFrames;

    // Recent frames while idle, so a phrase can include audio from before speech was confirmed.
    private readonly LinkedList<(float[] Frame, float Probability)> _preroll = new();
    // Frames of the phrase in progress; _phraseStart is the stream index of the first one.
    private readonly List<(float[] Frame, float Probability)> _phrase = [];
    private long _phraseStart;
    private long _frameIndex;
    private bool _inSpeech;
    private int _speechRun, _silenceRun;
    private long _lastSpeech;

    public PhraseSegmenter(SegmenterOptions? options = null)
    {
        _options = options ?? new SegmenterOptions();
        int Frames(double seconds) => Math.Max(1, (int)Math.Round(seconds / FrameSeconds));
        _minSpeechFrames = Frames(_options.MinSpeech);
        _endSilenceFrames = Frames(_options.EndSilence);
        _shortPhraseFrames = (int)Math.Round(_options.ShortPhrase / FrameSeconds); // 0 disables
        _shortEndSilenceFrames = Math.Max(_endSilenceFrames, Frames(_options.ShortPhraseEndSilence));
        _prePadFrames = Frames(_options.PrePad);
        _postPadFrames = Math.Min(Frames(_options.PostPad), _endSilenceFrames);
        _minPhraseFrames = Frames(_options.MinPhrase);
        _maxPhraseFrames = Frames(_options.MaxPhrase);
        _cutSearchFrames = Math.Min(Frames(_options.CutSearch), _maxPhraseFrames - 1);
        _prerollLimit = Math.Max(_minSpeechFrames + _prePadFrames, _minPhraseFrames);
    }

    /// <summary>Feeds one frame of <see cref="FrameSize"/> samples. Returns a finished phrase or null.</summary>
    public Phrase? Push(float[] frame, float speechProbability)
    {
        if (frame.Length != FrameSize) throw new ArgumentException($"frame must have {FrameSize} samples", nameof(frame));
        var index = _frameIndex++;
        return _inSpeech ? PushInSpeech(frame, speechProbability, index) : PushIdle(frame, speechProbability, index);
    }

    /// <summary>Ends the stream: returns the phrase in progress, if any.</summary>
    public Phrase? Flush(bool atMarker = false)
    {
        // A user cut may fall in the confirmation window of a word.
        if (atMarker && !_inSpeech && _speechRun > 0)
        {
            var take = Math.Min(_preroll.Count, _speechRun + _prePadFrames);
            _phraseStart = _frameIndex - take;
            _phrase.AddRange(_preroll.Skip(_preroll.Count - take));
            _preroll.Clear();
            _speechRun = 0;
            return Emit(take, carryRest: false);
        }
        if (!_inSpeech) return null;
        _inSpeech = false;
        var keep = (int)Math.Min(_phrase.Count, _lastSpeech - _phraseStart + 1 + _postPadFrames);
        return Emit(keep, carryRest: false);
    }

    private Phrase? PushIdle(float[] frame, float probability, long index)
    {
        _preroll.AddLast((frame, probability));
        while (_preroll.Count > _prerollLimit) _preroll.RemoveFirst();
        _speechRun = probability >= _options.StartThreshold ? _speechRun + 1 : 0;
        if (_speechRun < _minSpeechFrames) return null;

        // Speech confirmed: the phrase starts PrePad before the first speech frame.
        var take = Math.Min(_preroll.Count, _speechRun + _prePadFrames);
        _phrase.Clear();
        _phrase.AddRange(_preroll.Skip(_preroll.Count - take));
        _phraseStart = index - take + 1;
        _preroll.Clear();
        _inSpeech = true;
        _silenceRun = 0;
        _lastSpeech = index;
        return null;
    }

    private Phrase? PushInSpeech(float[] frame, float probability, long index)
    {
        _phrase.Add((frame, probability));
        if (probability >= _options.EndThreshold)
        {
            _silenceRun = 0;
            _lastSpeech = index;
        }
        else _silenceRun++;

        var speechFrames = _lastSpeech - _phraseStart + 1;
        var needed = speechFrames < _shortPhraseFrames ? _shortEndSilenceFrames : _endSilenceFrames;
        if (_silenceRun >= needed)
        {
            _inSpeech = false;
            _speechRun = 0;
            var keep = (int)(_lastSpeech - _phraseStart + 1) + _postPadFrames;
            // Tiny phrases borrow more of the trailing pause (all of it is already buffered).
            keep = Math.Min(_phrase.Count, Math.Max(keep, _minPhraseFrames));
            return Emit(keep, carryRest: false);
        }

        if (_phrase.Count >= _maxPhraseFrames)
        {
            // No pause for too long: cut at the quietest frame of the last CutSearch seconds.
            var from = _phrase.Count - _cutSearchFrames;
            var cut = from;
            for (var i = from; i < _phrase.Count; i++)
                if (_phrase[i].Probability < _phrase[cut].Probability) cut = i;
            var emitted = Emit(cut + 1, carryRest: true);
            if (_lastSpeech < _phraseStart)
            {
                // The cut landed in a pause and nothing after it is speech: the remainder is not a phrase,
                // only pre-roll for whatever comes next.
                foreach (var item in _phrase) _preroll.AddLast(item);
                while (_preroll.Count > _prerollLimit) _preroll.RemoveFirst();
                _phrase.Clear();
                _inSpeech = false;
                _speechRun = 0;
            }
            return emitted;
        }
        return null;
    }

    /// <summary>Emits the first <paramref name="count"/> frames of the phrase.</summary>
    private Phrase Emit(int count, bool carryRest)
    {
        var samples = new float[count * FrameSize];
        for (var i = 0; i < count; i++) _phrase[i].Frame.CopyTo(samples, i * FrameSize);
        var phrase = new Phrase(_phraseStart * FrameSeconds, (_phraseStart + count) * FrameSeconds, samples);

        var rest = _phrase.Skip(count).ToList();
        _phrase.Clear();
        if (carryRest)
        {
            // Speech goes on: the remainder starts the next phrase.
            _phrase.AddRange(rest);
            _phraseStart += count;
        }
        else
        {
            // The unused tail of the pause becomes pre-roll for the next phrase.
            foreach (var item in rest) _preroll.AddLast(item);
            while (_preroll.Count > _prerollLimit) _preroll.RemoveFirst();
        }
        return phrase;
    }
}
