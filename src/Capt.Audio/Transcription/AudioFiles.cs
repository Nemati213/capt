using System.IO;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Capt.Audio.Transcription;

internal static class AudioFiles
{
    private const int Rate = PhraseSegmenter.SampleRate;
    internal const int BlockSize = Rate * 300;

    // Keep a single resampler across cuts. The caller must finish processing each block
    // before advancing the iterator, since the next read reuses the buffer.
    internal static IEnumerable<(float[] Samples, double Start, List<(double Start, double End)> Speech)>
        ReadBlocks(string path, IReadOnlyList<(double Start, double End)> speech, CancellationToken cancellation,
                   double boundary = 0)
    {
        using var reader = new WaveFileReader(path);
        ISampleProvider samples = reader.ToSampleProvider();
        if (samples.WaveFormat.Channels == 2)
            samples = new StereoToMonoSampleProvider(samples) { LeftVolume = 0.5f, RightVolume = 0.5f };
        else if (samples.WaveFormat.Channels > 2)
            samples = new MultiplexingSampleProvider([samples], 1);
        if (samples.WaveFormat.SampleRate != PhraseSegmenter.SampleRate)
            samples = new WdlResamplingSampleProvider(samples, PhraseSegmenter.SampleRate);
        var count = (long)Math.Ceiling(reader.SampleCount * (double)Rate / reader.WaveFormat.SampleRate);
        var marker = (long)Math.Round(boundary * Rate);
        float[] buffer = [];
        var first = 0;
        for (long offset = 0; offset < count && first < speech.Count;)
        {
            cancellation.ThrowIfCancellationRequested();
            var start = offset / (double)Rate;
            var limit = Math.Min(offset + BlockSize, count);
            // A final-pass segment must never combine submitted speech with the unsent tail.
            var split = offset < marker && marker <= limit;
            var cut = split ? marker : limit;
            // Only move the cut if it would otherwise split speech. VAD intervals are chronological.
            for (var i = first; !split && i < speech.Count && speech[i].Start * Rate < limit && limit < count; i++)
            {
                var phrase = speech[i];
                if (phrase.End * Rate > limit && phrase.Start * Rate >= limit - Rate * 30)
                    cut = (long)Math.Round(phrase.Start * Rate);
            }
            int length = (int)(cut - offset), used = 0;
            if (buffer.Length != length) buffer = new float[length];
            while (used < length)
            {
                cancellation.ThrowIfCancellationRequested();
                var read = samples.Read(buffer, used, Math.Min(Rate, length - used));
                if (read == 0) break;
                used += read;
            }
            if (used == 0) yield break;
            if (used != length) Array.Resize(ref buffer, used);
            offset += used;
            var end = offset / (double)Rate;
            var local = new List<(double, double)>();
            for (var i = first; i < speech.Count && speech[i].Start < end; i++)
                local.Add((Math.Max(start, speech[i].Start) - start, Math.Min(end, speech[i].End) - start));
            while (first < speech.Count && speech[first].End <= end) first++;
            if (local.Count > 0) yield return (buffer, start, local);
            if (used != length) yield break;
        }
    }
}
