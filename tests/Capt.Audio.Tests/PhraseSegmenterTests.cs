using Capt.Audio.Transcription;

namespace Capt.Audio.Tests;

public class PhraseSegmenterTests
{
    private const double Frame = (double)PhraseSegmenter.FrameSize / PhraseSegmenter.SampleRate; // 0.032 s

    /// <summary>
    /// Runs the segmenter over a probability script. Every sample of frame i holds the value i,
    /// so a phrase tells exactly which frames it contains.
    /// </summary>
    private static List<Phrase> Run(IEnumerable<float> probabilities, SegmenterOptions? options = null, bool flush = true)
    {
        var segmenter = new PhraseSegmenter(options);
        var phrases = new List<Phrase>();
        var i = 0;
        foreach (var p in probabilities)
        {
            var frame = Enumerable.Repeat((float)i++, PhraseSegmenter.FrameSize).ToArray();
            if (segmenter.Push(frame, p) is { } phrase) phrases.Add(phrase);
        }
        if (flush && segmenter.Flush() is { } last) phrases.Add(last);
        return phrases;
    }

    private static IEnumerable<float> Span(double seconds, float probability) =>
        Enumerable.Repeat(probability, (int)Math.Round(seconds / Frame));

    private static IEnumerable<float> Script(params (double Seconds, float Probability)[] parts) =>
        parts.SelectMany(p => Span(p.Seconds, p.Probability));

    private static int FirstFrame(Phrase p) => (int)p.Samples[0];
    private static int LastFrame(Phrase p) => (int)p.Samples[^1];

    [Fact]
    public void SilenceProducesNothing()
    {
        Assert.Empty(Run(Span(30, 0.02f)));
    }

    [Fact]
    public void OnePhraseIsPaddedAroundTheSpeech()
    {
        // 1 s silence, 2 s speech, 2 s silence.
        var phrases = Run(Script((1, 0.05f), (2, 0.9f), (2, 0.05f)));

        var phrase = Assert.Single(phrases);
        Assert.Equal(1 - 0.3, phrase.StartSeconds, 1);  // PrePad
        Assert.Equal(3 + 0.2, phrase.EndSeconds, 1);    // PostPad
        Assert.Equal(phrase.Samples.Length, (int)Math.Round(phrase.Duration * PhraseSegmenter.SampleRate));
        Assert.Equal((int)Math.Round(phrase.StartSeconds / Frame), FirstFrame(phrase));
    }

    [Fact]
    public void ShortPauseKeepsOnePhraseLongPauseSplits()
    {
        var joined = Run(Script((0.5, 0f), (1.5, 0.9f), (0.3, 0.1f), (1.5, 0.9f), (2, 0f)));
        Assert.Single(joined);

        var split = Run(Script((0.5, 0f), (2.5, 0.9f), (1.0, 0.1f), (1.5, 0.9f), (2, 0f)));
        Assert.Equal(2, split.Count);
        Assert.True(split[1].StartSeconds >= split[0].EndSeconds, "phrases must not overlap");
    }

    [Fact]
    public void ShortPhraseNeedsALongerPauseToEnd()
    {
        // 1.5 s of speech is "short": a 1.0 s pause (laughter, hesitation) does not end it…
        Assert.Single(Run(Script((0.5, 0f), (1.5, 0.9f), (1.0, 0.1f), (1.5, 0.9f), (2, 0f))));
        // …a 1.5 s pause does.
        Assert.Equal(2, Run(Script((0.5, 0f), (1.5, 0.9f), (1.5, 0.1f), (1.5, 0.9f), (2, 0f))).Count);
        // Disabled: back to the plain 0.6 s rule.
        var plain = new SegmenterOptions { ShortPhrase = 0 };
        Assert.Equal(2, Run(Script((0.5, 0f), (1.5, 0.9f), (1.0, 0.1f), (1.5, 0.9f), (2, 0f)), plain).Count);
    }

    [Fact]
    public void HysteresisKeepsPhraseThroughUncertainFrames()
    {
        // 0.4 is below StartThreshold but above EndThreshold: it continues a phrase, never starts one.
        Assert.Single(Run(Script((1.5, 0.9f), (1.0, 0.4f), (1.5, 0.9f), (2, 0f))));
        Assert.Empty(Run(Script((5, 0.4f))));
    }

    [Fact]
    public void ClickShorterThanMinSpeechIsIgnored()
    {
        Assert.Empty(Run(Script((1, 0f), (0.1, 0.95f), (2, 0f))));
    }

    [Fact]
    public void ShortWordIsExtendedToMinPhrase()
    {
        var phrase = Assert.Single(Run(Script((1, 0f), (0.4, 0.9f), (2, 0f))));
        Assert.True(phrase.Duration >= 1.0 - Frame, $"duration {phrase.Duration}");
    }

    [Fact]
    public void EndlessSpeechIsCutAtTheQuietestPointWithoutLosingAudio()
    {
        // 50 s of speech with one dip at 17 s (inside the 15–20 s search window).
        var script = Script((17, 0.9f), (0.064, 0.4f), (32.936, 0.9f)).ToList();
        var phrases = Run(script, new SegmenterOptions { MaxPhrase = 20, CutSearch = 5 });

        Assert.True(phrases.Count >= 3);
        Assert.InRange(phrases[0].EndSeconds, 17.0, 17.2);
        Assert.All(phrases, p => Assert.True(p.Duration <= 20.0 + Frame, $"duration {p.Duration}"));
        // Consecutive phrases touch exactly: no frame is lost or duplicated.
        for (var i = 1; i < phrases.Count; i++)
            Assert.Equal(LastFrame(phrases[i - 1]) + 1, FirstFrame(phrases[i]));
    }

    [Fact]
    public void ForcedCutFollowedOnlyByPauseDoesNotBreakFlush()
    {
        // Speech right up to the length limit, then a short pause: the forced cut lands at the pause, so the
        // remainder has no speech at all. Flushing it used to compute a negative length (OverflowException).
        var options = new SegmenterOptions { MaxPhrase = 10, CutSearch = 5 };
        var phrases = Run(Script((9.8, 0.9f), (0.3, 0.1f)), options);
        var phrase = Assert.Single(phrases);
        Assert.InRange(phrase.EndSeconds, 9.7, 10.0);

        // Same, but more speech follows the pause: it must still come out as its own phrase.
        var more = Run(Script((9.8, 0.9f), (0.3, 0.1f), (0.2, 0.1f), (3, 0.9f), (2, 0f)), options);
        Assert.Equal(2, more.Count);
        Assert.True(more[1].StartSeconds >= more[0].EndSeconds);
    }

    [Fact]
    public void DefaultLimitCutsContinuousSpeechIntoPhrasesOfAtMostTenSeconds()
    {
        var phrases = Run(Script((35, 0.9f)));
        Assert.True(phrases.Count >= 4);
        Assert.All(phrases, p => Assert.True(p.Duration <= 10.0 + Frame, $"duration {p.Duration}"));
    }

    [Fact]
    public void FlushEmitsPhraseInProgress()
    {
        Assert.Empty(Run(Script((1, 0f), (3, 0.9f)), flush: false));
        var phrase = Assert.Single(Run(Script((1, 0f), (3, 0.9f))));
        Assert.Equal(4.0, phrase.EndSeconds, 1);
    }

    [Fact]
    public void PhrasesAfterTheFirstStartFromTheirOwnAudio()
    {
        var phrases = Run(Script((1, 0f), (1.5, 0.9f), (1.5, 0f), (1.5, 0.9f), (1.5, 0f)));
        Assert.Equal(2, phrases.Count);
        Assert.Equal(4.0 - 0.3, phrases[1].StartSeconds, 1);
        Assert.Equal((int)Math.Round(phrases[1].StartSeconds / Frame), FirstFrame(phrases[1]));
    }
}

public class SpeechFramerTests
{
    [Fact]
    public void StereoAt48kBecomesMonoFramesAt16k()
    {
        var framer = new SpeechFramer(48000, 2);
        var frames = new List<float[]>();
        var block = new float[480 * 2]; // 10 ms blocks, like the recorder delivers
        for (var b = 0; b < 300; b++)  // 3 s
        {
            for (var i = 0; i < 480; i++)
            {
                var t = (b * 480 + i) / 48000.0;
                block[2 * i] = block[2 * i + 1] = (float)(0.5 * Math.Sin(2 * Math.PI * 440 * t));
            }
            frames.AddRange(framer.Push(block));
        }
        // 3 s at 16 kHz = 48000 samples = 93.75 frames; the resampler holds back a few samples.
        Assert.InRange(frames.Count, 92, 94);
        Assert.All(frames, f => Assert.Equal(PhraseSegmenter.FrameSize, f.Length));
        var peak = frames.Skip(5).SelectMany(f => f).Max(Math.Abs);
        Assert.InRange(peak, 0.45f, 0.55f); // 440 Hz passes the low-pass untouched
    }

    [Fact]
    public void MonoAt16kPassesThroughExactly()
    {
        var framer = new SpeechFramer(16000, 1);
        var input = Enumerable.Range(0, 1500).Select(i => (float)i).ToArray();
        var frames = framer.Push(input);
        Assert.Equal(2, frames.Count);
        Assert.Equal(512f, frames[1][0]);
        var next = framer.Push(new float[100]);
        Assert.Single(next); // 1500 - 1024 = 476 left + 100 = 576 → one frame
        Assert.Equal(1024f, next[0][0]);
    }
}
