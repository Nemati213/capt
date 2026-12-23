using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Capt.App.Audio;
using Capt.App.Platform;
using Capt.App.UI;
using Capt.Core;
using Xunit.Abstractions;

namespace Capt.App.Tests;

/// <summary>
/// Stage 10.8 on the real desktop: shortcuts through RegisterHotKey, keys typed into the quick list, and the new
/// windows checked against an external capture. Keys are sent only after this process owns the combination
/// or after its own window is confirmed in the foreground, so other applications never receive them.
/// Run with the other capture tests while nobody uses the computer.
/// </summary>
[Collection(nameof(DesktopCaptureCollection))]
public class KeyboardCaptureTests(ITestOutputHelper output)
{
    private const uint WdaExcludeFromCapture = 0x11;
    private const ushort VkEscape = 0x1B, VkEnter = 0x0D, VkDown = 0x28;

    [DisplayAffinityTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SettingsTabAndPopupFollowThemeWhenReopened(bool stealth) => UiThread.Run(async () =>
    {
        WindowRenderTests.EnsureAppResources();
        var (session, settings, _) = WindowRenderTests.CreateSession(stealth);
        bool dark = false;
        using var themes = new ThemeManager(settings.Current, () => dark, () => false);
        using var hotkeys = new Win32Hotkeys();
        var window = new SettingsWindow(session, settings, new RecordingSession(settings: settings), new GlobalShortcuts(hotkeys));
        var privacy = WindowPrivacy.Current;
        var wasEnabled = privacy.Enabled;
        var wasQuitting = CaptWindow.IsQuitting;
        var opened = new TaskCompletionSource<bool>();
        hotkeys.SetHandler((_, pressed) =>
        {
            if (pressed) return;
            window.Present();
            opened.TrySetResult(window.IsVisible);
        });
        var shortcut = new Hotkey(ShortcutKey.F18);
        try
        {
            Assert.True(hotkeys.Register(1, shortcut));
            privacy.SetProtection(stealth);
            foreach (var useDark in new[] { false, true })
            {
                dark = useDark;
                themes.Refresh();
                opened = new TaskCompletionSource<bool>();
                Input.Chord((ushort)shortcut.Key);
                Assert.True(await opened.Task.WaitAsync(TimeSpan.FromSeconds(5)), privacy.Failure);
                await Settle();
                window.CloudCheckButton.BringIntoView();
                Assert.True(window.CloudCheckButton.Focus());
                await Tap(0x09);
                Assert.True(window.CheckButton.IsKeyboardFocused);
                Assert.Equal(!stealth, window.ProviderPicker.IsEnabled);
                var picker = window.AnswerLengthPicker;
                picker.BringIntoView();
                Assert.True(picker.Focus());
                var selected = picker.SelectedIndex;
                picker.IsDropDownOpen = true;
                await Settle();
                var popup = Assert.IsType<Popup>(picker.Template.FindName("PART_Popup", picker));
                Assert.True(popup.IsOpen);
                Assert.Same(window.FindResource("CardBrush"), Assert.IsType<Border>(popup.Child).Background);
                var source = Assert.IsType<HwndSource>(PresentationSource.FromVisual(popup.Child));
                Assert.True(GetWindowDisplayAffinity(source.Handle, out var affinity));
                Assert.Equal(stealth ? WdaExcludeFromCapture : 0u, affinity);
                await Tap(VkEscape);
                Assert.False(picker.IsDropDownOpen);
                Assert.Equal(selected, picker.SelectedIndex);
                window.Hide();
            }
        }
        finally
        {
            CaptWindow.IsQuitting = true;
            window.Close();
            CaptWindow.IsQuitting = wasQuitting;
            privacy.SetProtection(wasEnabled);
        }

        async Task Tap(ushort key)
        {
            Assert.Equal(new WindowInteropHelper(window).Handle, GetForegroundWindow());
            await Input.Tap(key);
        }
    });

    [DisplayAffinityTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StageTenShortcutsArriveThroughWindows(bool stealth) => UiThread.Run(async () =>
    {
        using var hotkeys = new Win32Hotkeys();
        var shortcuts = new GlobalShortcuts(hotkeys);
        hotkeys.SetHandler(shortcuts.Handle);
        var actions = new List<CaptAction>();
        shortcuts.Start(stealth, actions.Add, _ => true);
        try
        {
            var commands = ShortcutCommand.All
                .Where(c => c.Since > 1 && c.Action is not null && (stealth ? c.InStealthMode : c.InNormalMode)).ToList();
            Assert.NotEmpty(commands);
            foreach (var command in commands)
            {
                var action = command.Action!.Value;
                // Never type into another application: the key must belong to this process first.
                Assert.True(shortcuts.ShortcutFor(action) == command.Default.ToString(),
                    $"{command.Default} for «{command.Title}» is not registered. Unavailable: {string.Join(", ", shortcuts.Unavailable)}");
                var before = actions.Count;
                Input.Chord((ushort)command.Default.Key, command.Default.Modifiers.HasFlag(HotkeyModifiers.Shift));
                for (var attempt = 0; attempt < 40 && actions.Count == before; attempt++) await Task.Delay(25);
                Assert.Equal([action], actions.Skip(before));
                output.WriteLine($"{(stealth ? "Stealth" : "Normal")} · {command.Default} → {action}");
            }
            Assert.Empty(shortcuts.Unavailable);
        }
        finally { shortcuts.Stop(); }
    });

    [DisplayAffinityTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task QuickPickTakesRealKeysStaysProtectedAndNeverReturnsAfterHiding(bool protection) => UiThread.Run(async () =>
    {
        WindowRenderTests.EnsureAppResources();
        var privacy = WindowPrivacy.Current;
        var wasEnabled = privacy.Enabled;
        var wasQuitting = CaptWindow.IsQuitting;
        var applied = new List<string>();
        QuickPickContent Build() => new("Профиль", "Проверка 10.8",
        [
            new("Основной", "chrome", true, () => applied.Add("Основной")),
            new("Лекции", null, false, () => applied.Add("Лекции")),
            new("Созвоны", null, false, () => applied.Add("Созвоны"))
        ]);
        var picker = new QuickPickWindow();
        Window? backdrop = null;
        // Like the app, the list opens from a global shortcut, which allows it into the foreground.
        using var hotkeys = new Win32Hotkeys();
        var opened = new TaskCompletionSource();
        hotkeys.SetHandler((_, pressed) =>
        {
            if (pressed) return;
            picker.Open(CaptAction.PickProfile, Build);
            opened.TrySetResult();
        });
        var shortcut = new Hotkey(ShortcutKey.F18);
        async Task OpenAsync(bool requireFocus = true)
        {
            opened = new TaskCompletionSource();
            Input.Chord((ushort)shortcut.Key);
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Settle();
            if (requireFocus)
                Assert.True(GetForegroundWindow() == new WindowInteropHelper(picker).Handle,
                    "The quick list is not in the foreground; keys were not sent.");
        }
        try
        {
            Assert.True(hotkeys.Register(1, shortcut), $"{shortcut} is taken by another application.");
            privacy.SetProtection(protection);
            await OpenAsync();
            Assert.True(picker.IsVisible, privacy.Failure);
            var hwnd = new WindowInteropHelper(picker).Handle;
            Assert.True(GetWindowDisplayAffinity(hwnd, out var affinity));
            Assert.Equal(protection ? WdaExcludeFromCapture : 0u, affinity);

            // External capture: with protection the backdrop shows through, without it the list's margin does.
            var panel = ((System.Windows.Media.SolidColorBrush)picker.Background).Color.ToString()[3..];
            var area = Sample(picker.Header, new Point(-12, -12));
            backdrop = await BackdropAsync(area);
            Raise(hwnd);
            await Settle();
            await DisplayAffinityCaptureTests.AssertExternalCapture("wgc", area, protection ? "00FF00" : panel,
                protection ? "with the protected quick list on top" : "with the unprotected quick list on top");

            Assert.True(GetForegroundWindow() == hwnd, "The quick list lost the foreground; keys were not sent.");
            await Input.Tap(VkDown);
            await Input.Tap(VkEnter);
            Assert.Equal(["Лекции"], applied);
            Assert.False(picker.IsVisible);

            await OpenAsync();
            await Input.Tap('3');
            Assert.Equal(["Лекции", "Созвоны"], applied);

            await OpenAsync();
            await Input.Tap(VkEscape);
            Assert.False(picker.IsVisible);
            Assert.Equal(2, applied.Count);

            await OpenAsync(requireFocus: false);
            privacy.Hide();
            Assert.False(picker.IsVisible);
            await OpenAsync(requireFocus: false); // A shortcut while hidden opens nothing.
            Assert.False(picker.IsVisible);
            Assert.True(privacy.Resume());
            await Settle();
            Assert.False(picker.IsVisible);
            Assert.Equal(2, applied.Count);
        }
        finally
        {
            CaptWindow.IsQuitting = true;
            try
            {
                picker.Close();
                backdrop?.Close();
            }
            finally
            {
                CaptWindow.IsQuitting = wasQuitting;
                privacy.Resume();
                privacy.SetProtection(wasEnabled);
            }
        }
    });

    [DisplayAffinityTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FeedbackToastIsProtectedAndDroppedWhileHidden(bool protection) => UiThread.Run(async () =>
    {
        WindowRenderTests.EnsureAppResources();
        var privacy = WindowPrivacy.Current;
        var wasEnabled = privacy.Enabled;
        var (_, settings, _) = WindowRenderTests.CreateSession();
        using var feedback = new CommandFeedbackPresenter(settings);
        settings.Current.CommandFeedback = CommandFeedback.Notification;
        Window? backdrop = null;
        try
        {
            privacy.SetProtection(protection);
            feedback.Report("Проверка 10.8 · Буфер очищен");
            await Settle();
            var toast = Assert.Single(Application.Current.Windows.OfType<FeedbackToast>());
            Assert.True(toast.IsVisible);
            Assert.Equal("Проверка 10.8 · Буфер очищен", feedback.LastShown);
            var hwnd = new WindowInteropHelper(toast).Handle;
            Assert.True(GetWindowDisplayAffinity(hwnd, out var affinity));
            Assert.Equal(protection ? WdaExcludeFromCapture : 0u, affinity);
            Assert.False(Input.IsOwnWindowForeground() && GetForegroundWindow() == hwnd, "The notification took focus.");

            // A new message replaces the text and may move the window, so sample after the last one.
            feedback.Report("Проверка 10.8 · снова сверху", error: true);
            await Settle();
            var area = Sample((FrameworkElement)toast.Content, new Point(6, 6));
            backdrop = await BackdropAsync(area);
            Raise(hwnd);
            await Settle();
            Assert.True(toast.IsVisible);
            Assert.Equal(protection, await CaptureMatchesAsync(area, "00FF00"));

            privacy.Hide();
            Assert.False(toast.IsVisible);
            feedback.Report("Скрыто · не показывать");
            Assert.False(toast.IsVisible);
            Assert.True(privacy.Resume());
            await Settle();
            Assert.False(toast.IsVisible);
            Assert.Equal("Проверка 10.8 · снова сверху", feedback.LastShown);
        }
        finally
        {
            backdrop?.Close();
            foreach (var window in Application.Current.Windows.OfType<FeedbackToast>().ToArray()) window.Close();
            privacy.Resume();
            privacy.SetProtection(wasEnabled);
        }
    });

    /// <summary>
    /// The clear-buffer confirmation opens from a global shortcut. Receiving the hotkey is what lets Windows bring an
    /// ownerless dialog to the foreground, so the test opens it the same way.
    /// </summary>
    [DisplayAffinityTheory]
    [InlineData(true)]
    public Task OwnerlessConfirmationFromAShortcutIsProtectedOnTopAndEscapeCancels(bool protection) => UiThread.Run(async () =>
    {
        WindowRenderTests.EnsureAppResources();
        var privacy = WindowPrivacy.Current;
        var wasEnabled = privacy.Enabled;
        var dispatcher = Dispatcher.CurrentDispatcher;
        using var hotkeys = new Win32Hotkeys();
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? problem = null;
        hotkeys.SetHandler((_, pressed) =>
        {
            if (pressed) return;
            dispatcher.BeginInvoke(async () =>
            {
                await Task.Delay(400);
                var dialog = Application.Current.Windows.OfType<Window>().SingleOrDefault(w => w.Title == "Capt · Проверка 10.8");
                if (dialog is null) { problem = "The dialog did not open."; return; }
                var hwnd = new WindowInteropHelper(dialog).Handle;
                if (!GetWindowDisplayAffinity(hwnd, out var affinity) || affinity != WdaExcludeFromCapture)
                    problem = $"Display affinity is 0x{affinity:X}.";
                else if (!dialog.Topmost) problem = "The dialog is not on top.";
                if (problem is null && GetForegroundWindow() == hwnd) await Input.Tap(VkEscape);
                else
                {
                    problem ??= "The dialog is not in the foreground; Esc was not sent.";
                    dialog.Close();
                }
            });
            dispatcher.BeginInvoke(() => result.TrySetResult(
                PrivateDialog.Confirm(null, "Capt · Проверка 10.8", "Очистить тестовый буфер?", "Очистить")));
        });
        try
        {
            privacy.SetProtection(protection);
            var shortcut = new Hotkey(ShortcutKey.F18);
            Assert.True(hotkeys.Register(1, shortcut), $"{shortcut} is taken by another application.");
            Input.Chord((ushort)shortcut.Key);
            var accepted = await result.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(problem);
            Assert.False(accepted);
            await Settle();
        }
        finally { privacy.SetProtection(wasEnabled); }
    });

    private static async Task Settle()
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Task.Delay(150);
        Native.DwmFlush();
    }

    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002;

    /// <summary>Puts Capt's window back above the backdrop without moving it or taking focus.</summary>
    private static void Raise(nint hwnd) =>
        Assert.True(Native.SetWindowPos(hwnd, Native.HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | Native.SwpNoActivate));

    private static PixelRect Sample(FrameworkElement element, Point offset)
    {
        var point = element.PointToScreen(offset);
        return new PixelRect((int)point.X, (int)point.Y, CaptureProbe.SampleSize, CaptureProbe.SampleSize);
    }

    /// <summary>A capturable lime window under the sampled area, kept out of Capt's protection.</summary>
    private static async Task<Window> BackdropAsync(PixelRect area)
    {
        var backdrop = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false,
            Content = new Border { Background = Brushes.Lime }
        };
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backdrop.ContentRendered += (_, _) => rendered.TrySetResult();
        Assert.True(WindowPrivacy.Current.TryShow(backdrop));
        var hwnd = new WindowInteropHelper(backdrop).Handle;
        Assert.Null(DisplayAffinity.Apply(hwnd, false));
        Assert.True(Native.SetWindowPos(hwnd, Native.HwndTopmost, area.X - 40, area.Y - 40, 96, 96, Native.SwpNoActivate));
        await rendered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        return backdrop;
    }

    private static async Task<bool> CaptureMatchesAsync(PixelRect area, string rgb)
    {
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Native.DwmFlush();
        Native.DwmFlush();
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { typeof(KeyboardCaptureTests).Assembly.Location, "--capture-probe", "wgc",
                     area.X.ToString(CultureInfo.InvariantCulture), area.Y.ToString(CultureInfo.InvariantCulture), rgb })
            startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Cannot start capture probe.");
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        return process.ExitCode == 0;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
}
