using System.Windows;
using System.Windows.Interop;
using Capt.App.Audio;
using Capt.App.Platform;
using Capt.App.UI;
using Capt.Core;

namespace Capt.App.Tests;

[Collection(nameof(DesktopCaptureCollection))]
public class WindowPrivacyTests
{
    private static Window Offscreen() => new()
    {
        Left = -20000, Top = -20000, Width = 100, Height = 100,
        ShowActivated = false, ShowInTaskbar = false, Content = "Приватный текст"
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task FailureBlocksFirstFrameAndWarnsWithoutContent(bool modal) => UiThread.Run(() =>
    {
        var window = Offscreen();
        var shown = false;
        window.IsVisibleChanged += (_, _) => shown |= window.IsVisible;
        var privacy = new WindowPrivacy((handle, _) =>
        {
            Assert.False(Native.IsWindowVisible(handle));
            return "Win32 · 5";
        });
        var warnings = new List<string>();
        privacy.Warning += warnings.Add;
        try
        {
            privacy.SetProtection(true);
            Assert.False(modal ? privacy.ShowDialog(window) : privacy.TryShow(window));
            Assert.False(shown);
            Assert.True(privacy.Hidden);
            Assert.Equal(["Win32 · 5"], warnings);
            Assert.False(privacy.TryShow(window));
            Assert.Single(warnings);
        }
        finally { if (!modal) window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task FailedSwitchHidesAllWindowsUntilSuccessfulRetry() => UiThread.Run(() =>
    {
        var first = Offscreen();
        var second = Offscreen();
        var later = Offscreen();
        var fail = true;
        var privacy = new WindowPrivacy((handle, enable) =>
            enable && fail && handle == new WindowInteropHelper(first).Handle ? "error" : null);
        try
        {
            Assert.True(privacy.TryShow(first));
            Assert.True(privacy.TryShow(second));
            privacy.SetProtection(true);
            Assert.True(privacy.Hidden);
            Assert.False(first.IsVisible);
            Assert.False(second.IsVisible);
            Assert.False(privacy.TryShow(later));
            Assert.Equal(0, new WindowInteropHelper(later).Handle);
            Assert.False(privacy.Resume());
            fail = false;
            Assert.True(privacy.Resume());
            Assert.Null(privacy.Failure);
            Assert.True(privacy.TryShow(later));
            privacy.Hide();
            privacy.Hide();
            privacy.SetProtection(false);
            Assert.True(privacy.Hidden);
            Assert.False(later.IsVisible);
        }
        finally { first.Close(); second.Close(); later.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task NativeWindowsFollowTheSamePolicy() => UiThread.Run(() =>
    {
        const nint window = 42;
        var (applied, shows, hides, fail) = (new List<(nint, bool)>(), 0, 0, false);
        var privacy = new WindowPrivacy((handle, enable) =>
        {
            applied.Add((handle, enable));
            return fail && enable ? "error" : null;
        });
        bool TryShow() => privacy.TryShow(window, () => shows++, () => hides++);

        privacy.SetProtection(true);
        Assert.True(TryShow());
        Assert.Equal([(window, true)], applied); // Checked before the first frame.
        Assert.Equal((1, 0), (shows, hides));

        privacy.SetProtection(false);
        Assert.Equal((window, false), applied[^1]);
        privacy.Hide();
        Assert.Equal(1, hides);
        Assert.False(TryShow());
        Assert.True(privacy.Resume());

        privacy.Forget(window);
        applied.Clear();
        privacy.SetProtection(true);
        Assert.Empty(applied);
        fail = true;
        Assert.False(TryShow());
        Assert.True(privacy.Hidden);
        Assert.Equal((1, 1), (shows, hides));
        return Task.CompletedTask;
    });

    [Fact]
    public Task RealWindowsAndNewEditorsRespectHiddenState() => UiThread.Run(() =>
    {
        WindowRenderTests.EnsureAppResources();
        var (session, settings, _) = WindowRenderTests.CreateSession();
        var recording = new RecordingSession(settings: settings);
        using var ticker = new TickerPresenter(session);
        var answer = new AnswerWindow(session, settings, ticker);
        var live = new LiveTranscriptWindow(recording, settings);
        var editor = new PromptEditorWindow(new SystemPrompt { Name = "Личное", Text = "Инструкция" });
        var strip = new TickerWindow(session, "Ответ");
        var windows = new Window[] { answer, live, strip, editor };
        var privacy = WindowPrivacy.Current;
        var previous = privacy.Enabled;
        var quitting = CaptWindow.IsQuitting;
        try
        {
            CaptWindow.IsQuitting = true;
            privacy.SetProtection(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041));
            foreach (var window in windows)
            {
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = -20000;
                window.ShowActivated = false;
                window.ShowInTaskbar = false;
                if (window != editor) Assert.True(privacy.TryShow(window), privacy.Failure);
            }
            privacy.Hide();
            Assert.All(windows, window => Assert.False(window.IsVisible));
            Assert.False(privacy.TryShow(editor));
            Assert.True(privacy.Resume(), privacy.Failure);
            Assert.True(privacy.TryShow(editor), privacy.Failure);
        }
        finally
        {
            foreach (var window in windows) window.Close();
            CaptWindow.IsQuitting = quitting;
            privacy.SetProtection(previous);
            privacy.Resume();
        }
        return Task.CompletedTask;
    });

    [Fact]
    public Task NativeProtectionIsVerifiedBeforeFirstShowAndAfterHiding() => UiThread.Run(() =>
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) return Task.CompletedTask;
        var window = Offscreen();
        var applied = 0;
        var privacy = new WindowPrivacy((handle, enabled) =>
        {
            Assert.False(Native.IsWindowVisible(handle));
            applied++;
            return DisplayAffinity.Apply(handle, enabled);
        });
        try
        {
            privacy.SetProtection(true);
            Assert.True(privacy.TryShow(window), privacy.Failure);
            window.Hide();
            Assert.True(privacy.TryShow(window), privacy.Failure);
            Assert.Equal(2, applied);
            window.Hide();
            privacy.SetProtection(false);
            Assert.Null(privacy.Failure);
            Assert.Equal(3, applied);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });
}
