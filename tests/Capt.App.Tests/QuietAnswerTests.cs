using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Capt.App.Audio;
using Capt.App.Platform;
using Capt.App.UI;
using Capt.Core;

namespace Capt.App.Tests;

/// <summary>An answer to a command given in another program appears without taking the focus from that program.</summary>
public class QuietAnswerTests
{
    private const int WmGetMinMaxInfo = 0x24;

    [Theory]
    [InlineData(CaptAction.TypeQuestion)]
    [InlineData(CaptAction.RepeatRegion)]
    public Task AnswerArrivesInTheWindowClosedWhileMaximized(CaptAction command) => Check(async (window, session, settings) =>
    {
        window.WindowState = WindowState.Maximized;
        window.Close();
        Assert.True(IsZoomed(Handle(window)));
        var program = OtherProgram();
        try
        {
            if (command == CaptAction.TypeQuestion)
            {
                // The window appears before the request, so an error here would keep the question from being sent.
                using var analysis = new RecordingAnalysis(session, new RecordingSession(settings: settings), () => { });
                await analysis.AskAsync("Что такое DWM?", () => window.Present(activate: false));
            }
            else
            {
                await session.CaptureAsync(true);
                settings.Current.ActiveProfile.AutoSendScreenshots = true;
                await session.RepeatRegionAsync();
                window.Present(activate: false);
            }
            Assert.Null(session.ErrorMessage);
            Assert.False(string.IsNullOrEmpty(session.Answer));
            AssertQuiet(window, program);
            Assert.Equal(WindowState.Maximized, window.WindowState);
            Assert.True(IsZoomed(Handle(window)));
        }
        finally { program.Close(); }
    });

    [Fact]
    public Task WindowKeepsItsStateAndSizeAfterAppearingQuietly() => Check((window, _, _) =>
    {
        Assert.True(Native.GetWindowRect(Handle(window), out var frame));
        window.WindowState = WindowState.Maximized;
        var program = OtherProgram();
        try
        {
            // The window is already open the first time, then closed, then closed after a quiet appearance.
            for (var i = 0; i < 3; i++)
            {
                window.Present(activate: false);
                AssertQuiet(window, program);
                Assert.Equal(WindowState.Maximized, window.WindowState);
                Assert.True(IsZoomed(Handle(window)));
                Assert.True(window.ShowActivated);
                window.Close();
            }
            window.Present(activate: false);
            window.WindowState = WindowState.Normal;
            Assert.False(IsZoomed(Handle(window)));
            Assert.True(Native.GetWindowRect(Handle(window), out var restored));
            Assert.Equal(frame, restored);
        }
        finally { program.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(WindowState.Normal, false)]
    [InlineData(WindowState.Normal, true)]
    [InlineData(WindowState.Maximized, false)]
    [InlineData(WindowState.Maximized, true)]
    public Task MinimizedWindowComesBackFromTheTaskbar(WindowState before, bool hidden) => Check((window, _, _) =>
    {
        // Capt moves a resizable window to the screen, where the user works.
        window.ResizeMode = ResizeMode.CanMinimize;
        Assert.True(Native.GetWindowRect(Handle(window), out var frame));
        window.WindowState = before;
        window.WindowState = WindowState.Minimized;
        // Stealth Mode and the emergency hiding hide minimized windows too.
        if (hidden) window.Hide();
        Assert.True(Native.IsIconic(Handle(window)));
        var program = OtherProgram();
        try
        {
            window.Present(activate: false);
            AssertQuiet(window, program);
            Assert.False(Native.IsIconic(Handle(window)));
            Assert.Equal(before, window.WindowState);
            Assert.Equal(before == WindowState.Maximized, IsZoomed(Handle(window)));
            window.WindowState = WindowState.Normal;
            Assert.True(Native.GetWindowRect(Handle(window), out var restored));
            Assert.Equal(frame, restored);
        }
        finally { program.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(WindowState.Normal)]
    [InlineData(WindowState.Maximized)]
    public Task MainWindowMinimizedBeforeStealthModeComesBack(WindowState before) => Check(
        (session, settings) => new WorkspaceWindow(session, new WindowRenderTests.NoCommands(), settings, new TickerPresenter(session),
            new RecordingSession(settings: settings)), (window, _, _) =>
    {
        window.ResizeMode = ResizeMode.CanMinimize;
        Assert.True(Native.GetWindowRect(Handle(window), out var frame));
        window.WindowState = before;
        window.WindowState = WindowState.Minimized;
        // Stealth Mode hides the window. Leaving it opens the window for work, so this time it takes the focus.
        window.Hide();
        window.Present();
        Assert.True(Native.IsWindowVisible(Handle(window)));
        Assert.False(Native.IsIconic(Handle(window)));
        Assert.Equal(Handle(window), GetActiveWindow());
        Assert.Equal(before, window.WindowState);
        Assert.Equal(before == WindowState.Maximized, IsZoomed(Handle(window)));
        window.WindowState = WindowState.Normal;
        Assert.True(Native.GetWindowRect(Handle(window), out var restored));
        Assert.Equal(frame, restored);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StealthAnswerArrivesInTheMaximizedWindow(bool closed) => Check(
        (_, settings) => new LiveTranscriptWindow(new RecordingSession(settings: settings), settings), (window, _, settings) =>
    {
        window.WindowState = WindowState.Maximized;
        Assert.True(Native.GetWindowRect(Handle(window), out var frame));
        if (closed) window.Close();
        var program = OtherProgram();
        try
        {
            window.Display(new DisplayAnswer("Снимок", "Ответ", null), settings.Current.ActiveProfile.AnswerOutput);
            AssertQuiet(window, program);
            Assert.Equal("Ответ", window.Transcript.Text);
            Assert.Equal(WindowState.Maximized, window.WindowState);
            // The position chosen in the profile is for a window of the usual size.
            Assert.True(Native.GetWindowRect(Handle(window), out var shown));
            Assert.Equal(frame, shown);
        }
        finally { program.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task GuardRefusesTheFocusOnlyToItsWindowAndOnlyWhileItLasts() => Check((window, _, _) =>
    {
        var program = OtherProgram();
        try
        {
            using (new ActivationGuard(window))
            {
                SetActiveWindow(Handle(window));
                AssertQuiet(window, program);
            }
            SetActiveWindow(Handle(window));
            Assert.Equal(Handle(window), GetActiveWindow());
            using (new ActivationGuard(window)) SetActiveWindow(Handle(program));
            AssertQuiet(window, program);
        }
        finally { program.Close(); }
        return Task.CompletedTask;
    });

    private static void AssertQuiet(Window window, Window program)
    {
        Assert.True(Native.IsWindowVisible(Handle(window)));
        Assert.Equal(Handle(program), GetActiveWindow());
        Assert.False(window.IsActive);
    }

    private static Task Check(Func<AnswerWindow, CaptureSession, ISettingsStore, Task> check) =>
        Check((session, settings) => new AnswerWindow(session, settings, new TickerPresenter(session)), check);

    private static Task Check<T>(Func<CaptureSession, ISettingsStore, T> create, Func<T, CaptureSession, ISettingsStore, Task> check)
        where T : CaptWindow => UiThread.Run(async () =>
    {
        WindowRenderTests.EnsureAppResources();
        var privacy = WindowPrivacy.Current;
        var (quitting, enabled) = (CaptWindow.IsQuitting, privacy.Enabled);
        CaptWindow.IsQuitting = false;
        privacy.SetProtection(false);
        var settings = new MemorySettingsStore();
        var session = new CaptureSession(settings, new(new WindowRenderTests.FakeKeys(), new WindowRenderTests.FakeClient()),
            new(new WindowRenderTests.FakeKeys(), new WindowRenderTests.FakeClient()), new WindowRenderTests.FakeCapture(), new OneRegion());
        var window = create(session, settings);
        var activated = window.ShowActivated;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -20000;
        window.ShowInTaskbar = window.ShowActivated = false;
        HwndSource.FromHwnd(new WindowInteropHelper(window).EnsureHandle()).AddHook(MaximizeOffScreen);
        try
        {
            Assert.True(privacy.TryShow(window), privacy.Failure);
            window.ShowActivated = activated;
            await check(window, session, settings);
        }
        finally
        {
            CaptWindow.IsQuitting = true;
            window.Close();
            CaptWindow.IsQuitting = quitting;
            privacy.SetProtection(enabled);
        }
    });

    /// <summary>Keeps the maximized window away from the user's screen.</summary>
    private static IntPtr MaximizeOffScreen(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmGetMinMaxInfo) return 0;
        var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        info.MaxSize = new() { X = 900, Y = 600 };
        info.MaxPosition = new() { X = -20000, Y = 0 };
        Marshal.StructureToPtr(info, lParam, false);
        handled = true;
        return 0;
    }

    /// <summary>Stands for the program the user works in. Windows tracks the active window of each thread, even in the background.</summary>
    private static Window OtherProgram()
    {
        var window = new Window
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Width = 200, Height = 100,
            ShowInTaskbar = false, ShowActivated = false
        };
        window.Show();
        SetActiveWindow(Handle(window));
        Assert.Equal(Handle(window), GetActiveWindow());
        return window;
    }

    private static IntPtr Handle(Window window) => new WindowInteropHelper(window).Handle;

    private sealed class OneRegion : IRegionPicker
    {
        public Task<CaptureRegion?> SelectAsync(bool stealth, Action<bool> onDraggingChanged) =>
            Task.FromResult<CaptureRegion?>(new("test", new PixelRect(0, 0, 100, 100)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Native.Point Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetActiveWindow();
    [DllImport("user32.dll")] private static extern IntPtr SetActiveWindow(IntPtr window);
}
