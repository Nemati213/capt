using Capt.Audio.Transcription;

namespace Capt.Audio.Tests;

public class TranscriptTimelineTests
{
    [Fact]
    public void IdenticalDisplayTimestampsAndRepeatedWordsRemainDistinct()
    {
        var first = new TranscriptLine(1.01, 1.03, "да", "ru", TimeSpan.Zero);
        var second = first with { Start = 1.03, End = 1.07 };
        Assert.Equal(first.ToString(), second.ToString());
        var timeline = new TranscriptTimeline();
        timeline.Add(first);
        timeline.Add(second);
        var snapshot = timeline.Through(1.03);
        Assert.Empty(timeline.Through(1.03).Lines);
        Assert.Same(second, Assert.Single(timeline.Through(1.07).Lines));
        Assert.Same(first, Assert.Single(snapshot.Lines));
        Assert.Equal([first, second], timeline.Snapshot());
        Assert.Throws<ArgumentOutOfRangeException>(() => timeline.Through(1.01));
    }

    [Fact]
    public void SilentMarkDoesNotConsumeTextRecoveredByRefinement()
    {
        var timeline = new TranscriptTimeline();
        timeline.Add(new(0, 1, "один два", "ru", TimeSpan.Zero));
        timeline.Through(1);
        Assert.Empty(timeline.Through(3).Lines);
        TranscriptLine[] saved = [new(0, .5, "Один.", "ru", default), new(.5, 1, "Два.", "ru", default),
                                  new(1, 2, "Три.", "ru", default)];
        Assert.Same(saved[2], Assert.Single(TranscriptSlice.Remaining(saved, timeline.Boundary)));
    }
}
