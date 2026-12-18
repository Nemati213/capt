using NAudio.Dsp;

namespace Capt.Audio.Transcription;

/// <summary>
/// Converts the recorder's interleaved float audio (any rate, 1–2 channels) into 16 kHz mono frames
/// of <see cref="PhraseSegmenter.FrameSize"/> samples. Streaming: keeps the remainder between calls.
/// </summary>
public sealed class SpeechFramer
{
    private readonly int _channels;
    private readonly WdlResampler? _resampler;
    private readonly List<float> _pending = [];
    private float[] _mono = [];
    private float[] _resampled = [];

    public SpeechFramer(int sampleRate, int channels)
    {
        if (channels is < 1 or > 2) throw new ArgumentOutOfRangeException(nameof(channels));
        _channels = channels;
        if (sampleRate != PhraseSegmenter.SampleRate)
        {
            _resampler = new WdlResampler();
            _resampler.SetMode(true, 2, false);
            _resampler.SetFilterParms();
            _resampler.SetFeedMode(true); // we say how much input we have
            _resampler.SetRates(sampleRate, PhraseSegmenter.SampleRate);
        }
    }

    /// <summary>Adds audio and returns the complete frames now available.</summary>
    public List<float[]> Push(ReadOnlySpan<float> interleaved)
    {
        var frames = interleaved.Length / _channels;
        if (_mono.Length < frames) _mono = new float[frames];
        for (var i = 0; i < frames; i++)
            _mono[i] = _channels == 2 ? 0.5f * (interleaved[2 * i] + interleaved[2 * i + 1]) : interleaved[i];

        if (_resampler is null)
            for (var i = 0; i < frames; i++) _pending.Add(_mono[i]);
        else if (frames > 0)
        {
            var needed = _resampler.ResamplePrepare(frames, 1, out var inBuffer, out var inOffset);
            Array.Copy(_mono, 0, inBuffer, inOffset, needed);
            var maxOut = frames * PhraseSegmenter.SampleRate / 8000 + 64; // generous for any downsampling
            if (_resampled.Length < maxOut) _resampled = new float[maxOut];
            var produced = _resampler.ResampleOut(_resampled, 0, needed, maxOut, 1);
            for (var i = 0; i < produced; i++) _pending.Add(_resampled[i]);
        }

        var size = PhraseSegmenter.FrameSize;
        var complete = _pending.Count / size;
        var result = new List<float[]>(complete);
        for (var f = 0; f < complete; f++)
        {
            var frame = new float[size];
            _pending.CopyTo(f * size, frame, 0, size);
            result.Add(frame);
        }
        _pending.RemoveRange(0, complete * size);
        return result;
    }

    // Pad the detector frame only. Its synthetic tail must never advance the recording clock.
    internal float[]? Drain()
    {
        if (_pending.Count == 0) return null;
        var frame = new float[PhraseSegmenter.FrameSize];
        _pending.CopyTo(frame);
        _pending.Clear();
        return frame;
    }
}
