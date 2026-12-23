using Capt.Core;

namespace Capt.Core.Tests;

public class CaptActionTests
{
    [Fact]
    public void ShortcutsUseCtrlAltPrefix()
    {
        Assert.Equal("Ctrl+Alt+R", CaptAction.CaptureRegion.Shortcut());
        Assert.Equal("Ctrl+Alt+Enter", CaptAction.Send.Shortcut());
        Assert.Equal("Ctrl+Alt+G", CaptAction.SendTranscript.Shortcut());
        Assert.Equal("Ctrl+Alt+B", CaptAction.ToggleRecording.Shortcut());
        Assert.Equal("E", CaptAction.CaptureRegion.AlternateKeyLabel());
        Assert.Equal("D", CaptAction.CaptureScreen.AlternateKeyLabel());
        Assert.Null(CaptAction.Send.AlternateKeyLabel());
    }

    [Fact]
    public async Task NormalModeRules()
    {
        var harness = new Harness();
        var session = harness.Create();
        await session.LoadApiKeyIfNeededAsync();

        Assert.False(CaptAction.Send.IsEnabled(session)); // No screenshot yet.
        Assert.False(CaptAction.SaveKey.IsEnabled(session)); // Draft equals the saved key.
        Assert.True(CaptAction.ToggleWindow.IsEnabled(session));
        Assert.True(CaptAction.CaptureRegion.IsEnabled(session));

        await session.CaptureAsync(false);
        session.DraftApiKey = "sk-other";
        Assert.True(CaptAction.Send.IsEnabled(session));
        Assert.True(CaptAction.SaveKey.IsEnabled(session));
    }

    [Fact]
    public async Task StealthBlocksWindowCommands()
    {
        var harness = new Harness();
        harness.Settings.Current.StealthMode = true;
        var session = harness.Create();
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        session.DraftApiKey = "sk-other";

        Assert.True(CaptAction.Send.IsEnabled(session));
        await session.SendAsync();
        Assert.Single(harness.Client.Calls);
        foreach (var action in new[] { CaptAction.ToggleWindow, CaptAction.Settings, CaptAction.SaveKey, CaptAction.Send })
            Assert.False(action.IsEnabled(session), action.ToString());
        foreach (var action in new[] { CaptAction.CaptureRegion, CaptAction.CaptureScreen, CaptAction.ToggleRecording, CaptAction.SendTranscript, CaptAction.ToggleStealth, CaptAction.Quit })
            Assert.True(action.IsEnabled(session), action.ToString());
        Assert.True(CaptAction.Quit.IsMenuOnlyInStealth());
        Assert.False(CaptAction.ToggleStealth.IsMenuOnlyInStealth());
        Assert.False(CaptAction.CaptureRegion.IsMenuOnlyInStealth());
    }

    [Fact]
    public async Task OnlyHideAndQuitWhileSelecting()
    {
        var harness = new Harness();
        var session = harness.Create();
        var picker = new BlockingPicker();
        var blocked = new CaptureSession(harness.Settings, new(harness.Keys, harness.Client),
            new(harness.GeminiKeys, harness.GeminiClient), harness.Capture, picker);

        var capture = blocked.CaptureAsync(true);
        Assert.True(blocked.IsSelecting);
        foreach (var action in CaptActions.All)
            Assert.Equal(action is CaptAction.HideContent or CaptAction.Quit, action.IsEnabled(blocked));

        picker.Finish(null);
        Assert.False(await capture);
        Assert.True(blocked.IsIdle);
    }

    private sealed class BlockingPicker : IRegionPicker
    {
        private readonly TaskCompletionSource<CaptureRegion?> _result = new();

        public Task<CaptureRegion?> SelectAsync(bool stealth, Action<bool> onDraggingChanged) => _result.Task;

        public void Finish(CaptureRegion? region) => _result.SetResult(region);
    }
}
