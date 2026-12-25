using Capt.Audio;
using Capt.Audio.Transcription;
using NAudio.Wave;

namespace Capt.Audio.Tests;

/// <summary>Sound held in memory: conversion for the model and the check that somebody spoke.</summary>
public class SpokenTextTests
{
    private sealed class Loudness : IVoiceDetector
    {
        public float Probability(float[] frame) => frame.Max(Math.Abs) > .05f ? 1 : 0;
        public void Reset() { }
        public void Dispose() { }
    }

    [Theory]
    [InlineData(48_000, 2, 32)]
    [InlineData(44_100, 1, 16)]
    [InlineData(16_000, 4, 32)]
    public void AnyMicrophoneFormatBecomesMonoSpeech(int rate, int channels, int bits)
    {
        var format = bits == 32 ? WaveFormat.CreateIeeeFloatWaveFormat(rate, channels) : new WaveFormat(rate, bits, channels);
        using var data = new MemoryStream();
        using (var writer = new BinaryWriter(data, System.Text.Encoding.UTF8, leaveOpen: true))
            for (var i = 0; i < rate; i++)
                for (var channel = 0; channel < channels; channel++)
                {
                    // Channels that differ show whether they are averaged.
                    var value = channel % 2 == 0 && channels > 1 ? .6f : .2f;
                    if (bits == 32) writer.Write(value);
                    else writer.Write((short)(value * short.MaxValue));
                }
        var speech = MicrophoneRecorder.ToSpeech(data.ToArray(), format);
        Assert.InRange(speech.Length, 15_900, 16_100);
        Assert.All(speech[2_000..14_000], sample => Assert.Equal(channels > 1 ? .4f : .2f, sample, 2));
        Assert.Empty(MicrophoneRecorder.ToSpeech([], format));
    }

    [Fact]
    public async Task SilenceNeverReachesTheModelAndSpeechKeepsItsPlace()
    {
        var calls = new List<IReadOnlyList<(double Start, double End)>>();
        Task<IReadOnlyList<TimedText>> Transcribe(float[] samples, string language,
            IReadOnlyList<(double Start, double End)> speech, CancellationToken cancellation)
        {
            Assert.Equal("ru", language);
            calls.Add(speech);
            return Task.FromResult<IReadOnlyList<TimedText>>([new(1, 2, " Что такое "), new(2, 3, "граф? "), new(3, 4, " ")]);
        }
        Assert.Equal("", await SpokenText.RecognizeAsync(new float[32_000], "ru", new Loudness(), Transcribe));
        Assert.Equal("", await SpokenText.RecognizeAsync([], "ru", new Loudness(), Transcribe));
        Assert.Empty(calls);
        var samples = new float[64_000];
        Array.Fill(samples, .3f, 16_000, 32_000);
        Assert.Equal("Что такое граф?", await SpokenText.RecognizeAsync(samples, "ru", new Loudness(), Transcribe));
        var (start, end) = Assert.Single(Assert.Single(calls));
        Assert.InRange(start, .5, 1);
        Assert.InRange(end, 3, 3.5);
    }
}
