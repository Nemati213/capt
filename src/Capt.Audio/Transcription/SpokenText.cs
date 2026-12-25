namespace Capt.Audio.Transcription;

/// <summary>Recognizes one short recording that is already in memory, such as a spoken question.</summary>
public static class SpokenText
{
    public delegate Task<IReadOnlyList<TimedText>> Transcribe(float[] samples16k, string language,
        IReadOnlyList<(double Start, double End)> speech, CancellationToken cancellation);

    /// <summary>Returns an empty text when nobody spoke. Whisper would invent words from the silence.</summary>
    public static async Task<string> RecognizeAsync(float[] samples16k, string language, IVoiceDetector vad,
                                                    Transcribe transcribe, CancellationToken cancellation = default)
    {
        var speech = await Task.Run(() =>
        {
            using var segmenter = new StreamSegmenter(PhraseSegmenter.SampleRate, 1, vad);
            return segmenter.Push(samples16k).Concat(segmenter.FinishSection(mark: false))
                .Select(phrase => (phrase.StartSeconds, phrase.EndSeconds)).ToArray();
        }, cancellation).ConfigureAwait(false);
        if (speech.Length == 0) return "";
        var segments = await transcribe(samples16k, language, speech, cancellation).ConfigureAwait(false);
        return string.Join(" ", segments.Select(segment => segment.Text.Trim()).Where(text => text.Length > 0));
    }
}
