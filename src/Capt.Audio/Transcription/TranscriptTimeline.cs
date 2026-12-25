namespace Capt.Audio.Transcription;

/// <summary>One interval of recorded audio. Times are unrounded seconds from the first sample.</summary>
public sealed record TranscriptSlice(double Start, double End, IReadOnlyList<TranscriptLine> Lines)
{
    // The final pass can change punctuation and the number of lines. Never use live line
    // counts or text matching to locate the remainder in the saved transcript.
    public static IEnumerable<TranscriptLine> Remaining(IReadOnlyList<TranscriptLine> saved, double boundary) =>
        saved.Where(line => (boundary == 0 || line.End > boundary) && !string.IsNullOrWhiteSpace(line.Text));
}

/// <summary>Owned by LiveTranscriber under its stream lock. A mark never removes lines from the recording.</summary>
internal sealed class TranscriptTimeline
{
    private readonly List<TranscriptLine> _lines = [];
    private int _next;
    public double Boundary { get; private set; }
    public void Add(TranscriptLine line) => _lines.Add(line);
    public IReadOnlyList<TranscriptLine> Snapshot() => _lines.ToArray();

    /// <summary>Lines heard in the last <paramref name="length"/> seconds, whole. The mark stays where it is.</summary>
    public TranscriptSlice Recent(double seconds, double length)
    {
        var start = Math.Max(0, seconds - length);
        return new(start, seconds, _lines.Where(line => line.End > start && line.End <= seconds).ToArray());
    }

    public TranscriptSlice Through(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < Boundary) throw new ArgumentOutOfRangeException(nameof(seconds));
        var first = _next;
        while (_next < _lines.Count && _lines[_next].End <= seconds) _next++;
        var slice = new TranscriptSlice(Boundary, seconds, _lines.GetRange(first, _next - first));
        if (first != _next) Boundary = seconds;
        return slice;
    }
}
