using Capt.Core;

namespace Capt.Core.Tests;

public sealed class RequestBufferTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LimitRejectsExtraCaptureWithoutDroppingAnything(bool stealth)
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = stealth;
        var session = rig.Create();
        for (var i = 0; i < 5; i++) await session.CaptureAsync(i % 2 == 0);
        var shots = session.Buffer.Screenshots.ToArray();
        Assert.Equal(5, shots.Length);
        Assert.True(session.ScreenshotBufferFull);
        Assert.False(session.CanCapture);
        Assert.Contains("Лимит", session.BufferLabel);
        await session.CaptureAsync(true);
        Assert.Equal(5, rig.Capture.Regions.Count);
        Assert.Equal(shots, session.Buffer.Screenshots);
        Assert.Same(shots[4], session.Screenshot);
        Assert.Empty(rig.Client.Calls);
        Assert.Equal(0, rig.Keys.Loads);
        Assert.Equal("Снимок 5 из 5", session.ScreenshotPosition);
        session.BrowseScreenshots(forward: true);
        Assert.Same(shots[0], session.Screenshot);
        Assert.Equal("Снимок 1 из 5", session.ScreenshotPosition);
        session.BrowseScreenshots();
        Assert.Same(shots[4], session.Screenshot);
        session.BrowseScreenshots();
        Assert.Same(shots[3], session.Screenshot);
        session.DiscardScreenshot();
        Assert.Equal([shots[0], shots[1], shots[2], shots[4]], session.Buffer.Screenshots);
        Assert.True(session.CanCapture);
        Assert.Same(shots[4], session.Screenshot);
    }

    [Fact]
    public async Task ChangingLimitModeAndAutoSendNeverUploadsPriorAttachments()
    {
        var rig = new Harness();
        var session = rig.Create();
        var profile = rig.Settings.Current.ActiveProfile;
        await session.CaptureAsync(false);
        await session.CaptureAsync(false);
        var manual = session.Buffer.Screenshots.ToArray();
        profile.ScreenshotLimit = 1;
        session.RefreshBufferProfile();
        session.ToggleStealth();
        Assert.False(session.CanCapture);
        profile.AutoSendScreenshots = true;
        session.RefreshBufferProfile();
        Assert.True(session.CanCapture);
        Assert.Empty(rig.Client.Calls);
        await session.CaptureAsync(true);
        Assert.Single(rig.Client.Calls);
        Assert.Equal(manual, session.Buffer.Screenshots);
        Assert.False(session.CanSend);
        profile.AutoSendScreenshots = false;
        session.RefreshBufferProfile();
        Assert.False(session.CanCapture);
        Assert.True(session.CanSend);
        Assert.Same(manual[1], session.Screenshot);
        await session.SendAsync();
        Assert.Same(manual[0], Assert.Single(session.Buffer.Screenshots));
        Assert.Equal(2, rig.Client.Calls.Count);
    }

    [Fact]
    public async Task RevokingAutoSendDuringCaptureRespectsAnAlreadyFullBuffer()
    {
        var rig = new Harness();
        var session = rig.Create();
        var profile = rig.Settings.Current.ActiveProfile;
        profile.ScreenshotLimit = 1;
        await session.CaptureAsync(false);
        var manual = session.Screenshot;
        profile.AutoSendScreenshots = true;
        session.RefreshBufferProfile();
        session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(session.IsCapturing) && session.IsCapturing)
                profile.AutoSendScreenshots = false;
        };
        await session.CaptureAsync(false);
        Assert.Empty(rig.Client.Calls);
        Assert.Same(manual, Assert.Single(session.Buffer.Screenshots));
        Assert.Same(manual, session.Screenshot);
        Assert.Contains("Буфер заполнен", session.QueueNotice);
    }

    [Fact]
    public async Task SuccessfulRetryRemovesOnlyTheSubmittedImageEvenAfterProfileChange()
    {
        var rig = new Harness();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        var first = session.Screenshot;
        await session.CaptureAsync(true);
        rig.Client.Respond = () => throw new ProviderException("offline");
        await session.SendAsync();
        Assert.Equal(2, session.Buffer.Screenshots.Count);
        rig.Client.Respond = () => "ok";
        var previous = rig.Settings.Current.ActiveProfileId;
        rig.Settings.Current.AddProfile("Второй");
        session.RefreshBufferProfile();
        Assert.Null(session.Screenshot);
        Assert.Empty(session.Buffer.Screenshots);
        await session.RetryAnalysisAsync();
        Assert.Empty(session.Buffer.Screenshots);
        rig.Settings.Current.ActiveProfileId = previous;
        session.RefreshBufferProfile();
        Assert.Same(first, Assert.Single(session.Buffer.Screenshots));
        Assert.Same(first, session.Screenshot);
        Assert.Empty(rig.Create().Buffer.Screenshots);
    }

    [Fact]
    public async Task RemovingOneAttachmentUsesIdentityAndKeepsTheSelectedPreview()
    {
        var session = new Harness().Create();
        await session.CaptureAsync(false);
        var first = session.Screenshot!;
        await session.CaptureAsync(false);
        var selected = session.Screenshot!;
        session.Discard(first);
        Assert.Same(selected, session.Screenshot);
        Assert.Same(selected, Assert.Single(session.Buffer.Screenshots));
        var entry = RecordingEntry.FromCapt(Path.Combine(Path.GetTempPath(), "2026-12-18_01-02-04_000_123.wav"));
        var earlier = new BufferedTranscript(entry, "ещё раз", false);
        var later = earlier with { };
        session.BufferTranscript(earlier);
        session.BufferTranscript(later);
        session.Discard(later);
        session.Discard(later);
        Assert.Same(earlier, Assert.Single(session.Buffer.Transcripts));
        session.ClearBuffer();
        Assert.Null(session.Screenshot);
        Assert.False(session.HasAttachments);
    }

    [Fact]
    public async Task ClearingIsScopedToCurrentProfileAndLeavesSubmittedScreenshotsAlone()
    {
        var rig = new Harness();
        var session = rig.Create();
        var original = rig.Settings.Current.ActiveProfileId;
        await session.CaptureAsync(false);
        var originalShot = session.Screenshot!;
        rig.Settings.Current.AddProfile("Второй");
        session.RefreshBufferProfile();
        session.Discard(originalShot);
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        var locked = session.Screenshot!;
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Client.RespondImage = _ => reply.Task;
        var send = session.SendAsync();
        Assert.False(session.CanDiscard(locked));
        await session.CaptureAsync(false);
        session.ClearBuffer();
        Assert.Same(locked, Assert.Single(session.Buffer.Screenshots));
        reply.SetResult("готово");
        await send;
        Assert.Empty(session.Buffer.Screenshots);
        rig.Settings.Current.ActiveProfileId = original;
        session.RefreshBufferProfile();
        Assert.Same(originalShot, Assert.Single(session.Buffer.Screenshots));
    }

    [Fact]
    public async Task RemovingRecordingLeavesOtherTextAndImagesInMemory()
    {
        var rig = new Harness();
        var session = rig.Create();
        var one = RecordingEntry.FromCapt(Path.Combine(Path.GetTempPath(), "2026-12-18_01-02-03_000_123.wav"));
        var two = RecordingEntry.FromCapt(Path.Combine(Path.GetTempPath(), "2026-12-18_01-02-04_000_123.wav"));
        session.BufferTranscript(new(one, "первый"));
        session.BufferTranscript(new(two, "второй"));
        await session.CaptureAsync(false);
        session.RecordingRemoved(one);
        Assert.Equal("второй", Assert.Single(session.Buffer.Transcripts).Text);
        Assert.Single(session.Buffer.Screenshots);
        Assert.Empty(rig.Client.TranscriptCalls);
        Assert.Empty(rig.Client.Calls);
    }
}
