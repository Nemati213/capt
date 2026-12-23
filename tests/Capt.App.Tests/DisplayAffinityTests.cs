using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Capt.App.Platform;
using Capt.App.UI;
using Capt.Core;
using Xunit.Abstractions;

namespace Capt.App.Tests;

[CollectionDefinition(nameof(DesktopCaptureCollection), DisableParallelization = true)]
public class DesktopCaptureCollection;

internal sealed class DisplayAffinityTheoryAttribute : TheoryAttribute
{
    public DisplayAffinityTheoryAttribute()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) || !Environment.UserInteractive)
            Skip = "Requires an interactive desktop on Windows 10 version 2004 or later.";
    }
}

[Collection(nameof(DesktopCaptureCollection))]
public class DisplayAffinityCaptureTests(ITestOutputHelper output)
{
    private const uint WdaExcludeFromCapture = 0x11;

    [DisplayAffinityTheory]
    [InlineData("gdi", false, RenderMode.Default)]
    [InlineData("wgc", false, RenderMode.Default)]
    [InlineData("gdi", true, RenderMode.Default)]
    [InlineData("wgc", true, RenderMode.Default)]
    [InlineData("wgc", false, RenderMode.SoftwareOnly)]
    [InlineData("wgc", true, RenderMode.SoftwareOnly)]
    public Task ExternalCaptureFollowsProtectionWhileWindowStaysVisible(string backend, bool overlay, RenderMode mode) => UiThread.Run(async () =>
    {
        var monitors = Monitors.All();
        Assert.NotEmpty(monitors);
        foreach (var monitor in monitors)
        {
            output.WriteLine($"Testing {monitor.Id}, work area {monitor.WorkArea}");
            await CheckMonitor(monitor.WorkArea, backend, overlay, mode);
        }
    });

    [DisplayAffinityTheory]
    [InlineData("gdi", false)]
    [InlineData("wgc", true)]
    public Task MicaRespectsCaptureProtection(string backend, bool dark) => UiThread.Run(async () =>
    {
        WindowRenderTests.EnsureAppResources();
        using var themes = new ThemeManager(new AppSettings(), () => dark, () => false, () => true);
        await CheckMonitor(Monitors.All().First().WorkArea, backend, false, RenderMode.Default, mica: true);
    });

    private async Task CheckMonitor(PixelRect workArea, string backend, bool overlay, RenderMode mode, bool mica = false)
    {
        var x = workArea.X + workArea.Width / 2;
        var y = workArea.Y + workArea.Height / 2;
        const int sampleSize = CaptureProbe.SampleSize;
        var area = new PixelRect(x - sampleSize / 2, y - sampleSize / 2, sampleSize, sampleSize);

        var backdrop = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Content = new Border { Background = Brushes.Lime },
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            Width = 160,
            Height = 160
        };

        // Use Capt's actual click-through overlay HWND, with a solid marker on its transparent surface.
        Window window = overlay ? new AnswerLineWindow
        {
            Content = new Border { Background = Brushes.Magenta, Width = 36, Height = 36 }
        } : new CaptWindow
        {
            Style = mica ? (Style)Application.Current.FindResource("MicaWindow") : null,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Content = new Border { Background = Brushes.Magenta, Margin = new Thickness(mica ? 8 : 0) },
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            Width = 96,
            Height = 96
        };
        var wasEnabled = WindowPrivacy.Current.Enabled;
        var wasQuitting = CaptWindow.IsQuitting;
        try
        {
            WindowPrivacy.Current.SetProtection(false);
            var backdropHwnd = await ShowAtAsync(backdrop, x - 80, y - 80, 160);
            await AssertExternalCapture(backend, area, "00FF00", "with only the backdrop visible");
            // Startup applies the saved setting before the workspace or the status overlay has an HWND.
            WindowPrivacy.Current.SetProtection(true);
            Assert.Null(DisplayAffinity.Apply(backdropHwnd, false));
            var hwnd = await ShowAtAsync(window, x - 48, y - 48, 96);
            if (mica && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
            {
                Assert.True(((CaptWindow)window).MicaActive);
                Assert.Equal(0, Native.DwmGetWindowAttribute(hwnd, Native.DwmSystemBackdropType, out int backdropType, sizeof(int)));
                Assert.Equal(Native.DwmBackdropMainWindow, backdropType);
            }
            var target = HwndSource.FromHwnd(hwnd).CompositionTarget;
            target.RenderMode = mode;
            output.WriteLine($"Windows {Environment.OSVersion.Version}, WPF rendering tier {RenderCapability.Tier >> 16}, target {target.RenderMode}.");

            await AssertExternalCapture(backend, area, "00FF00", "when first shown with protection enabled");
            WindowPrivacy.Current.SetProtection(false);
            await AssertExternalCapture(backend, area, "FF00FF", "before re-enabling protection");

            WindowPrivacy.Current.SetProtection(true);
            // Leave the fixture backdrop capturable even though it shares the test runner's WPF application.
            Assert.Null(DisplayAffinity.Apply(backdropHwnd, false));
            Assert.True(GetWindowDisplayAffinity(hwnd, out var affinity),
                $"GetWindowDisplayAffinity failed: {Marshal.GetLastWin32Error()}");
            Assert.Equal(WdaExcludeFromCapture, affinity);
            Assert.True(Native.IsWindowVisible(hwnd));
            Assert.Equal(0, Native.DwmGetWindowAttribute(hwnd, Native.DwmCloaked, out int cloaked, sizeof(int)));
            Assert.Equal(0, cloaked);
            await AssertExternalCapture(backend, area, "00FF00", "with protection enabled");

            WindowPrivacy.Current.SetProtection(false);
            await AssertExternalCapture(backend, area, "FF00FF", "after disabling protection");
        }
        finally
        {
            CaptWindow.IsQuitting = true;
            try
            {
                window.Close();
                backdrop.Close();
            }
            finally
            {
                CaptWindow.IsQuitting = wasQuitting;
                WindowPrivacy.Current.SetProtection(wasEnabled);
            }
        }
    }

    [DisplayAffinityTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task NewComboBoxListHasItsOwnProtectionAndClosesOnHide(bool enabled) => UiThread.Run(async () =>
    {
        var privacy = WindowPrivacy.Current;
        var previous = privacy.Enabled;
        var list = new ComboBox { ItemsSource = new[] { "Тестовый источник" } };
        var window = new Window
        {
            ShowInTaskbar = false, ShowActivated = false, Width = 240, Height = 100, Content = list
        };
        try
        {
            privacy.SetProtection(enabled);
            Assert.True(privacy.TryShow(window), privacy.Failure);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            list.IsDropDownOpen = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var item = Assert.IsType<ComboBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(0));
            var source = Assert.IsType<HwndSource>(PresentationSource.FromVisual(item));
            Assert.NotEqual(new WindowInteropHelper(window).Handle, source.Handle);
            Assert.True(GetWindowDisplayAffinity(source.Handle, out var affinity));
            Assert.Equal(enabled ? WdaExcludeFromCapture : 0u, affinity);
            privacy.Hide();
            Assert.False(list.IsDropDownOpen);
            Assert.False(window.IsVisible);
        }
        finally
        {
            window.Close();
            privacy.SetProtection(previous);
            privacy.Resume();
        }
    });

    private static async Task<nint> ShowAtAsync(Window window, int x, int y, int size)
    {
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.ContentRendered += (_, _) => rendered.TrySetResult();
        Assert.True(WindowPrivacy.Current.TryShow(window));
        var hwnd = new WindowInteropHelper(window).Handle;
        Assert.True(Native.SetWindowPos(hwnd, Native.HwndTopmost, x, y, size, size, Native.SwpNoActivate));
        await rendered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        return hwnd;
    }

    internal static async Task AssertExternalCapture(string backend, PixelRect area, string rgb, string phase)
    {
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Native.DwmFlush();
        Native.DwmFlush();

        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add(typeof(DisplayAffinityCaptureTests).Assembly.Location);
        startInfo.ArgumentList.Add("--capture-probe");
        startInfo.ArgumentList.Add(backend);
        startInfo.ArgumentList.Add(area.X.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add(area.Y.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add(rgb);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Cannot start capture probe.");
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(process.ExitCode == 0, $"External capture {phase} failed: {await errors}");
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);
}
