using Capt.Core;

namespace Capt.Core.Tests;

public class StatusButtonTests
{
    private static async Task<(StatusButton Button, CaptureSession Session, Harness Harness)> ReadyAsync(
        TimeSpan? autoStart = null)
    {
        var harness = new Harness();
        harness.Settings.Current.StealthMode = true;
        harness.Settings.Current.ActiveProfile.AutoSendScreenshots = true;
        harness.Client.Respond = () => "Первая   строка\nвторая";
        var session = harness.Create();
        var button = new StatusButton(session, harness.Settings, autoStart ?? TimeSpan.FromMinutes(1));
        await session.CaptureAsync(false);
        Assert.Equal(StealthStatus.Ready, session.StealthStatus);
        return (button, session, harness);
    }

    [Fact]
    public async Task ToggleScrollsTheAnswerOnOneLine()
    {
        var (button, _, _) = await ReadyAsync();
        var redraws = 0;
        button.Changed += () => redraws++;

        button.Toggle();
        Assert.Equal("Первая строка вторая", button.ScrollingText);
        Assert.False(button.IsAutoStartPending);
        button.Toggle();
        Assert.Null(button.ScrollingText);
        button.Toggle();
        button.Finish();
        Assert.Null(button.ScrollingText);
        Assert.Equal(4, redraws);
    }

    [Fact]
    public async Task ReadyStartsOnePassAfterTheDelay()
    {
        var (button, _, _) = await ReadyAsync(TimeSpan.FromMilliseconds(60));
        Assert.True(button.IsAutoStartPending);
        Assert.Null(button.ScrollingText);
        for (var attempt = 0; attempt < 50 && button.ScrollingText is null; attempt++) await Task.Delay(20);
        Assert.NotNull(button.ScrollingText);
    }

    [Fact]
    public async Task AnswerShortcutsAndNewCapturesCancelThePass()
    {
        var (button, session, _) = await ReadyAsync(TimeSpan.FromMilliseconds(60));
        button.CancelAutoStart(); // Ctrl+Alt+A, P or M pressed.
        await Task.Delay(150);
        Assert.Null(button.ScrollingText);

        button.Toggle();
        Assert.NotNull(button.ScrollingText);
        await session.CaptureAsync(false); // Status changes to Snd and back to Rdy.
        Assert.Null(button.ScrollingText);
        Assert.True(button.IsAutoStartPending);

        session.ToggleStealth();
        Assert.False(button.IsAutoStartPending);
        Assert.Null(button.AvailableAnswer);
        button.Toggle();
        Assert.Null(button.ScrollingText);
    }

    [Fact]
    public async Task NothingToScrollAfterAnError()
    {
        var (button, session, harness) = await ReadyAsync();
        harness.Client.Respond = () => throw new ProviderException("нет");
        await session.CaptureAsync(false);
        Assert.Equal(StealthStatus.Failed, session.StealthStatus);
        button.Toggle();
        Assert.Null(button.ScrollingText);
    }

    [Fact]
    public void WidthOpacityAndSpeedAreClampedAndSaved()
    {
        var harness = new Harness();
        var session = harness.Create();
        using var button = new StatusButton(session, harness.Settings);
        Assert.Equal(60, button.Width);
        Assert.Equal(1.0, button.Opacity);
        Assert.Equal(42, button.Speed);

        button.AdjustWidth(-1);
        button.AdjustWidth(-5);
        Assert.Equal(40, harness.Settings.Current.AnswerOutput.StatusItemWidth);
        button.AdjustWidth(20);
        Assert.Equal(160, button.Width);

        button.AdjustOpacity(-4);
        Assert.Equal(0.6, button.Opacity, 3);
        button.AdjustOpacity(-20);
        Assert.Equal(1, harness.Settings.Current.AnswerOutput.StatusItemOpacityStep);

        button.AdjustSpeed(1);
        Assert.Equal(48, button.Speed);
        button.AdjustSpeed(-20);
        Assert.Equal(12, harness.Settings.Current.AnswerOutput.StatusItemScrollSpeed);

        harness.Settings.Current.AnswerOutput.StatusItemWidth = 500;
        Assert.Equal(60, button.Width);
    }

    [Fact]
    public void ButtonSitsBeforeTheNotificationArea()
    {
        // The taskbar measured on a 2880×1800 display at 200%.
        var taskbar = new PixelRect(0, 1704, 2880, 96);
        var notify = new PixelRect(2192, 1704, 688, 96);
        Assert.Equal(new PixelRect(2192 - 8 - 120, 1704, 120, 96), StatusButtonPlacement.Frame(taskbar, notify, 2, 60));
        Assert.Equal(new PixelRect(2880 - 4 - 60, 1704, 60, 96), StatusButtonPlacement.Frame(taskbar, null, 1, 60));
        // A vertical taskbar on the right.
        Assert.Equal(new PixelRect(1860, 800 - 4 - 32, 60, 32),
                     StatusButtonPlacement.Frame(new PixelRect(1860, 0, 60, 1040), new PixelRect(1860, 800, 60, 240), 1, 60));
    }
}
