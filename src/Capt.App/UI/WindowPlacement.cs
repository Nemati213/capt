using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.UI;

/// <summary>Remembers a window's frame between launches, like a macOS frame autosave name.</summary>
internal static class WindowPlacement
{
    public static void Attach(Window window, string name, ISettingsStore settings)
    {
        if (settings.Current.WindowPlacements.TryGetValue(name, out var saved) && IsOnScreen(saved))
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = saved[0];
            window.Top = saved[1];
            if (window.ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip)
            {
                window.Width = Math.Max(saved[2], window.MinWidth);
                window.Height = Math.Max(saved[3], window.MinHeight);
            }
        }

        void Save()
        {
            if (window.WindowState != WindowState.Normal || !window.IsLoaded) return;
            var frame = new[] { window.Left, window.Top, window.ActualWidth, window.ActualHeight };
            settings.Update(current => current.WindowPlacements[name] = frame);
        }

        window.Closing += (_, _) => Save();
        window.IsVisibleChanged += (_, e) =>
        {
            if (!(bool)e.NewValue) Save();
        };
    }

    /// <summary>Ctrl+W hides the window, like Close Window on macOS.</summary>
    public static void AddCloseShortcut(Window window) =>
        window.InputBindings.Add(new KeyBinding(new RelayCommand(window.Close), Key.W, ModifierKeys.Control));

    public static void FitToWorkArea(Window window)
    {
        if (window.WindowState != WindowState.Normal) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero || !Native.GetWindowRect(handle, out var rect) ||
            Monitors.ForWindow(handle) is not { } monitor || monitor.WorkArea.IsEmpty) return;

        var frame = new PixelRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        var fit = Fit(frame, monitor.WorkArea);
        if (frame == fit) return;
        Native.SetWindowPos(handle, IntPtr.Zero, fit.X, fit.Y, fit.Width, fit.Height,
                            Native.SwpNoZOrder | Native.SwpNoActivate);
    }

    // Both rectangles are native pixels, after Windows has applied the window's current DPI.
    internal static PixelRect Fit(PixelRect frame, PixelRect workArea)
    {
        var width = Math.Min(frame.Width, workArea.Width);
        var height = Math.Min(frame.Height, workArea.Height);
        return new PixelRect(Math.Clamp(frame.X, workArea.X, workArea.Right - width),
                             Math.Clamp(frame.Y, workArea.Y, workArea.Bottom - height), width, height);
    }

    private static bool IsOnScreen(double[] frame)
    {
        if (frame.Length != 4 || !frame.All(double.IsFinite) || frame[2] <= 0 || frame[3] <= 0) return false;
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                              SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var title = new Rect(frame[0], frame[1], Math.Max(frame[2], 100), 40);
        return screen.IntersectsWith(title);
    }
}

internal sealed class RelayCommand(Action execute) : ICommand
{
    public event EventHandler? CanExecuteChanged
    {
        add { }
        remove { }
    }

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter) => execute();
}
