using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Capt.App.Audio;
using Capt.App.Platform;
using Capt.App.UI;
using Capt.Core;

namespace Capt.App.Tests;

/// <summary>A streamed answer appears only in windows that carry the capture protection, and never while hidden.</summary>
[Collection(nameof(DesktopCaptureCollection))]
public class StreamingCaptureTests
{
    private const uint WdaExcludeFromCapture = 0x11;

    [DisplayAffinityTheory]
    [InlineData(TextDestination.Window, true)]
    [InlineData(TextDestination.Overlay, true)]
    [InlineData(TextDestination.Taskbar, true)]
    [InlineData(TextDestination.Window, false)]
    [InlineData(TextDestination.Overlay, false)]
    [InlineData(TextDestination.Taskbar, false)]
    public Task StreamedPartsFollowProtectionAndStayHiddenAfterHideContent(TextDestination target, bool protect) =>
        UiThread.Run(async () =>
    {
        WindowRenderTests.EnsureAppResources();
        var privacy = WindowPrivacy.Current;
        var wasEnabled = privacy.Enabled;
        var wasQuitting = CaptWindow.IsQuitting;
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth: true);
        settings.Current.ActiveProfile.AutoSendScreenshots = true;
        settings.Current.AnswerOutput.HideFullScreen = false;
        var recording = new RecordingSession(new FakeRecording().Start, settings: settings,
            listSources: () => [FakeRecording.Source]);
        using var button = new StatusButton(session, settings, TimeSpan.FromMinutes(1));
        var buttonWindow = new StatusButtonWindow(button, session, () => { });
        using var router = new OutputRouter(session, recording, settings);
        router.SetDestination(false, target);
        using var lineView = new AnswerLineView(settings);
        using var liveView = new AnswerLineView(settings, live: true);
        var line = new StealthAnswerLine(lineView, settings, scrollStep: TimeSpan.FromMinutes(1));
        using var display = new ProfileDisplay(router, recording, settings, button, line, liveView);
        privacy.Changed += Follow;
        void Follow()
        {
            router.SetHidden(privacy.Hidden);
            buttonWindow.Refresh();
        }
        AnswerStream? live = null;
        var release = new TaskCompletionSource<string>();
        client.Stream = async (stream, token) =>
        {
            live = stream;
            stream!.Append("Тестовая часть ответа");
            return await release.Task.WaitAsync(token);
        };
        Window? Shown() => target switch
        {
            TextDestination.Window => display.Window,
            TextDestination.Overlay => lineView.Window,
            _ => buttonWindow
        };
        bool HasText() => target switch
        {
            TextDestination.Window => display.Window?.Transcript.Text.Contains("Тестовая часть") == true,
            TextDestination.Overlay => line.IsGrowing,
            _ => button.ScrollingText?.Contains("Тестовая часть") == true
        };
        Task? capture = null;
        try
        {
            privacy.SetProtection(protect);
            capture = session.CaptureAsync(false);
            await Until(HasText);
            var window = Assert.IsAssignableFrom<Window>(Shown());
            var hwnd = new WindowInteropHelper(window).Handle;
            Assert.True(window.IsVisible);
            Assert.True(GetWindowDisplayAffinity(hwnd, out var affinity), $"GetWindowDisplayAffinity: {Marshal.GetLastWin32Error()}");
            Assert.Equal(protect ? WdaExcludeFromCapture : 0u, affinity);

            privacy.Hide();
            live!.Append(" и новая часть после скрытия");
            await Task.Delay(100);
            Assert.False(window.IsVisible);
            Assert.False(line.IsVisible);
            Assert.Null(button.ScrollingText);

            release.SetResult("Тестовая часть ответа и конец.");
            await capture;
            Assert.False(window.IsVisible);
            Assert.Equal(1, router.AnswerCount);
        }
        finally
        {
            release.TrySetResult("");
            if (capture is not null) await capture;
            privacy.Changed -= Follow;
            line.Dismiss();
            privacy.Resume();
            CaptWindow.IsQuitting = true;
            try
            {
                display.Window?.Close();
                buttonWindow.Close();
            }
            finally
            {
                CaptWindow.IsQuitting = wasQuitting;
                privacy.SetProtection(wasEnabled);
            }
        }
    });

    private static async Task Until(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 300 && !condition(); attempt++) await Task.Delay(10);
        Assert.True(condition(), "Потоковый ответ не появился.");
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);
}
