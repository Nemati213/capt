using System.IO;
using System.Runtime.InteropServices;
using Capt.Audio.Transcription;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Capt.Audio;

/// <summary>The microphone could not be used. The message is ready to be shown.</summary>
public sealed class MicrophoneException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Listens to the default Windows microphone. The sound stays in memory and is never written to disk.
/// Nothing is captured before <see cref="Start"/> and after <see cref="Finish"/> or <see cref="Dispose"/>.
/// </summary>
public sealed class MicrophoneRecorder : IDisposable
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private readonly WasapiCapture _capture;
    private readonly WaveFormat _format;
    private readonly MemoryStream _data = new();
    private readonly ManualResetEventSlim _stopped = new();
    private long _length;
    private bool _finished;

    private MicrophoneRecorder(WasapiCapture capture)
    {
        _capture = capture;
        _format = capture.WaveFormat;
        capture.DataAvailable += (_, e) =>
        {
            lock (_data)
            {
                if (_finished || Length >= Limit) return;
                _data.Write(e.Buffer, 0, e.BytesRecorded);
                Volatile.Write(ref _length, _data.Length);
            }
        };
        capture.RecordingStopped += (_, _) => _stopped.Set();
    }

    public TimeSpan Length => TimeSpan.FromSeconds(Volatile.Read(ref _length) / (double)_format.AverageBytesPerSecond);

    /// <summary>Opening a wireless headset can take a second or more, so call this away from the UI thread.</summary>
    public static MicrophoneRecorder Start()
    {
        MicrophoneRecorder? recorder = null;
        try
        {
            using var devices = new MMDeviceEnumerator();
            if (!devices.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console))
                throw new MicrophoneException("Микрофон не найден. Подключите его или выберите в параметрах звука Windows.");
            recorder = new MicrophoneRecorder(new WasapiCapture(devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console)));
            recorder._capture.StartRecording();
            return recorder;
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            recorder?.Dispose();
            throw new MicrophoneException(error is UnauthorizedAccessException || error.HResult == unchecked((int)0x80070005)
                ? "Windows не даёт Capt доступ к микрофону. Разрешите его в «Параметры → Конфиденциальность и защита → Микрофон»."
                : "Не удалось включить микрофон. Возможно, он занят другой программой.", error);
        }
    }

    /// <summary>Switches the microphone off and returns 16 kHz mono speech.</summary>
    public float[] Finish()
    {
        Stop();
        lock (_data)
        {
            var speech = ToSpeech(_data.ToArray(), _format);
            _data.SetLength(0);
            return speech;
        }
    }

    private void Stop()
    {
        lock (_data)
        {
            if (_finished) return;
            _finished = true;
        }
        _capture.StopRecording();
        _stopped.Wait(TimeSpan.FromSeconds(1));
    }

    internal static float[] ToSpeech(byte[] data, WaveFormat format)
    {
        using var source = new RawSourceWaveStream(new MemoryStream(data), format);
        var samples = source.ToSampleProvider();
        var channels = format.Channels;
        var mono = new List<float>(data.Length / Math.Max(1, format.BlockAlign));
        var buffer = new float[format.SampleRate * channels];
        for (int read; (read = samples.Read(buffer, 0, buffer.Length)) > 0;)
            // Microphone arrays have more than two channels.
            for (var i = 0; i + channels <= read; i += channels)
            {
                var sum = 0f;
                for (var channel = 0; channel < channels; channel++) sum += buffer[i + channel];
                mono.Add(sum / channels);
            }
        if (format.SampleRate == PhraseSegmenter.SampleRate) return mono.ToArray();

        var resampler = new WdlResamplingSampleProvider(new Memory(mono.ToArray(), format.SampleRate), PhraseSegmenter.SampleRate);
        var result = new List<float>((int)((long)mono.Count * PhraseSegmenter.SampleRate / format.SampleRate) + 64);
        for (int read; (read = resampler.Read(buffer, 0, buffer.Length)) > 0;) result.AddRange(buffer.AsSpan(0, read));
        return result.ToArray();
    }

    private sealed class Memory(float[] samples, int rate) : ISampleProvider
    {
        private int _position;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            count = Math.Min(count, samples.Length - _position);
            Array.Copy(samples, _position, buffer, offset, count);
            _position += count;
            return count;
        }
    }

    public void Dispose()
    {
        Stop();
        _capture.Dispose();
        lock (_data) _data.SetLength(0);
    }
}
