using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Capt.Audio.Transcription;

/// <summary>Speech probability (0–1) for consecutive 16 kHz frames of 512 samples.</summary>
public interface IVoiceDetector : IDisposable
{
    float Probability(float[] frame);
    void Reset();
}

/// <summary>
/// Silero VAD v5 (MIT, https://github.com/snakers4/silero-vad) through ONNX Runtime on the CPU.
/// The model is stateful: each frame is fed with the last 64 samples of the previous one and the recurrent state.
/// One instance per stream; not thread-safe.
/// </summary>
public sealed class SileroVad : IVoiceDetector
{
    private const int Context = 64;
    private readonly InferenceSession _session;
    private readonly float[] _input = new float[Context + PhraseSegmenter.FrameSize];
    private float[] _state = new float[2 * 1 * 128];
    private readonly DenseTensor<long> _sampleRate = new(new[] { (long)PhraseSegmenter.SampleRate }, new[] { 1 });

    public SileroVad(string modelPath)
    {
        var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
        _session = new InferenceSession(modelPath, options);
    }

    public float Probability(float[] frame)
    {
        if (frame.Length != PhraseSegmenter.FrameSize) throw new ArgumentException("frame must have 512 samples");
        Array.Copy(_input, PhraseSegmenter.FrameSize, _input, 0, Context); // previous tail → context
        Array.Copy(frame, 0, _input, Context, frame.Length);
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input", new DenseTensor<float>(_input.ToArray(), new[] { 1, _input.Length })),
            NamedOnnxValue.CreateFromTensor("state", new DenseTensor<float>(_state, new[] { 2, 1, 128 })),
            NamedOnnxValue.CreateFromTensor("sr", _sampleRate),
        };
        using var outputs = _session.Run(inputs);
        float probability = 0;
        foreach (var output in outputs)
        {
            if (output.Name == "output") probability = output.AsTensor<float>().GetValue(0);
            else if (output.Name == "stateN") _state = output.AsTensor<float>().ToArray();
        }
        return probability;
    }

    public void Reset()
    {
        Array.Clear(_input);
        _state = new float[2 * 1 * 128];
    }

    public void Dispose() => _session.Dispose();
}

/// <summary>Recorder audio in, phrases out: <see cref="SpeechFramer"/> → <see cref="IVoiceDetector"/> → <see cref="PhraseSegmenter"/>.</summary>
public sealed class StreamSegmenter : IDisposable
{
    private SpeechFramer _framer;
    private readonly IVoiceDetector _vad;
    private PhraseSegmenter _segmenter;
    private readonly int _rate, _channels;
    private readonly SegmenterOptions? _options;
    private long _frames, _origin;

    internal double Position => (double)_frames / _rate;

    public StreamSegmenter(int sampleRate, int channels, IVoiceDetector vad, SegmenterOptions? options = null)
    {
        _rate = sampleRate;
        _channels = channels;
        _options = options;
        _framer = new SpeechFramer(sampleRate, channels);
        _vad = vad;
        _segmenter = new PhraseSegmenter(options);
    }

    public List<Phrase> Push(ReadOnlySpan<float> interleaved)
    {
        _frames += interleaved.Length / _channels;
        var phrases = new List<Phrase>();
        foreach (var frame in _framer.Push(interleaved))
            if (_segmenter.Push(frame, _vad.Probability(frame)) is { } phrase) phrases.Add(OnClock(phrase));
        return phrases;
    }

    private Phrase OnClock(Phrase phrase)
    {
        var offset = (double)_origin / _rate;
        var start = offset + phrase.StartSeconds;
        var end = Math.Min(Position, offset + phrase.EndSeconds);
        var length = (int)Math.Round((end - start) * PhraseSegmenter.SampleRate);
        return new(start, end, length < phrase.Samples.Length ? phrase.Samples[..length] : phrase.Samples);
    }

    public Phrase? Flush() => _segmenter.Flush() is { } last ? OnClock(last) : null;

    internal IEnumerable<Phrase> FinishSection(bool mark)
    {
        if (_frames == _origin) yield break;
        if (_framer.Drain() is { } frame && _segmenter.Push(frame, _vad.Probability(frame)) is { } phrase)
            yield return OnClock(phrase);
        if (_segmenter.Flush(mark || _origin > 0) is { } last) yield return OnClock(last);
        if (!mark) yield break;
        // Keep the VAD's voice state but never carry pre-roll or partial frames into the next request.
        _origin = _frames;
        _framer = new SpeechFramer(_rate, _channels);
        _segmenter = new PhraseSegmenter(_options);
    }

    public void Dispose() => _vad.Dispose();
}
