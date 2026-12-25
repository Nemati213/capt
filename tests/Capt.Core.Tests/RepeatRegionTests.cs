using Capt.Core;

namespace Capt.Core.Tests;

public sealed class RepeatRegionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CapturesTheLastRegionWithoutAsking(bool stealth)
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = stealth;
        var session = rig.Create();
        Assert.False(CaptAction.RepeatRegion.IsEnabled(session));
        Assert.Contains("Сначала", CaptAction.RepeatRegion.UnavailableReason(session));
        Assert.False(await session.RepeatRegionAsync());
        await session.CaptureAsync(false);
        Assert.Null(session.LastRegion);

        await session.CaptureAsync(true);
        var region = rig.Picker.Result;
        rig.Picker.Result = null;
        Assert.False(await session.CaptureAsync(true));
        Assert.Equal(!stealth, await session.RepeatRegionAsync());
        Assert.Equal(2, rig.Picker.StealthCalls.Count);
        Assert.Equal([null, region, region], rig.Capture.Regions);
        Assert.Equal(3, session.Buffer.Screenshots.Count);
        Assert.Empty(rig.Client.Calls);
    }

    [Fact]
    public async Task FollowsAutomaticSendAndTheLimitAndReportsALostDisplay()
    {
        var rig = new Harness();
        var profile = rig.Settings.Current.ActiveProfile;
        profile.ScreenshotLimit = 1;
        var session = rig.Create();
        await session.CaptureAsync(true);
        Assert.False(CaptAction.RepeatRegion.IsEnabled(session));
        Assert.Contains("Лимит", CaptAction.RepeatRegion.UnavailableReason(session));
        profile.AutoSendScreenshots = true;
        await session.RepeatRegionAsync();
        Assert.Single(rig.Client.Calls);
        Assert.Single(session.Buffer.Screenshots);
        profile.AutoSendScreenshots = false;
        session.ClearBuffer();
        rig.Capture.Error = CaptureException.RegionUnavailable();
        await session.RepeatRegionAsync();
        Assert.Contains("Выделенная область больше не доступна", session.ErrorMessage);
        Assert.False(session.HasAttachments);
    }
}
