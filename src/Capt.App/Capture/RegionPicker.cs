using System.Windows;
using Capt.App.Platform;
using Capt.Core;
using Microsoft.Win32;

namespace Capt.App.Capture;

/// <summary>
/// Covers every display with a selection window. Normal mode dims the screen, shows a hint and takes focus.
/// Stealth mode draws nothing, keeps the current app active and cancels with Esc or the right mouse button.
/// </summary>
internal sealed class RegionPicker : IRegionPicker
{
    public async Task<CaptureRegion?> SelectAsync(bool stealth, Action<bool> onDraggingChanged)
    {
        var monitors = Monitors.All();
        if (monitors.Count == 0) throw CaptureException.DisplayUnavailable();

        var previousForeground = Native.GetForegroundWindow();
        var completion = new TaskCompletionSource<CaptureRegion?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Finish(CaptureRegion? region) => completion.TrySetResult(region);
        void Fail(Exception error) => completion.TrySetException(error);

        var dispatcher = Application.Current.Dispatcher;
        EventHandler displaysChanged = (_, _) =>
            dispatcher.BeginInvoke(() => Fail(CaptureException.DisplayUnavailable()));
        EventHandler deactivated = (_, _) => Finish(null);
        SelectionWindow? escapeWindow = null;
        CaptureRegion? selection = null;

        // Show the same desktop that the screenshot will contain, without Capt's own windows.
        var hidden = OwnWindows.Hide([.. OwnWindows.ShownDuringSelection]);
        var windows = new List<SelectionWindow>();
        try
        {
            foreach (var monitor in monitors)
                windows.Add(new SelectionWindow(monitor, stealth, onDraggingChanged, Finish));

            SystemEvents.DisplaySettingsChanged += displaysChanged;
            var cursor = Monitors.UnderCursor();
            var keyWindow = windows.FirstOrDefault(window => window.Monitor.Id == cursor?.Id) ?? windows[0];
            foreach (var window in windows)
                if (!window.TryShow()) return null;
            foreach (var window in windows)
                if (!window.TryShowHint()) return null;

            if (stealth)
            {
                // The windows never take focus, so Esc is reserved only while the selection is open.
                escapeWindow = keyWindow;
                Native.RegisterHotKey(keyWindow.Handle, SelectionWindow.EscapeHotKeyId, 0, Native.VkEscape);
            }
            else
            {
                // The windows are already on screen: activation is the slowest step of opening.
                Native.SetForegroundWindow(keyWindow.Handle);
                Application.Current.Deactivated += deactivated;
            }

            selection = await completion.Task;
            RestoreFocus(stealth, selection, previousForeground);
            return selection;
        }
        finally
        {
            SystemEvents.DisplaySettingsChanged -= displaysChanged;
            Application.Current.Deactivated -= deactivated;
            if (escapeWindow is not null) Native.UnregisterHotKey(escapeWindow.Handle, SelectionWindow.EscapeHotKeyId);
            foreach (var window in windows) window.Dispose();
            hidden.Dispose();
            if (selection is not null)
            {
                // The screenshot is next. Without capture protection it would still show the dimmed desktop.
                Native.DwmFlush();
                Native.DwmFlush();
            }
        }
    }

    private static void RestoreFocus(bool stealth, CaptureRegion? selection, IntPtr previousForeground)
    {
        if (stealth || previousForeground == IntPtr.Zero) return;
        Native.GetWindowThreadProcessId(previousForeground, out var owner);
        var wasOwnWindow = owner == (uint)Environment.ProcessId;
        // A cancelled selection hands focus back to the app the user was in.
        // After a capture Capt keeps focus, because the workspace opens next.
        if (wasOwnWindow || selection is null) Native.SetForegroundWindow(previousForeground);
    }
}
