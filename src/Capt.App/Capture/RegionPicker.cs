using System.Windows;
using System.Windows.Interop;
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
    private const int EscapeHotKeyId = 0xCA70;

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
        HwndSource? escapeSource = null;
        HwndSourceHook escapeHook = (IntPtr _, int message, IntPtr wParam, IntPtr _, ref bool handled) =>
        {
            if (message == Native.WmHotKey && wParam.ToInt32() == EscapeHotKeyId)
            {
                handled = true;
                Finish(null);
            }
            return IntPtr.Zero;
        };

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
                if (!WindowPrivacy.Current.TryShow(window)) return null;

            if (stealth)
            {
                // The windows never take focus, so Esc is reserved only while the selection is open.
                escapeSource = HwndSource.FromHwnd(keyWindow.Handle);
                escapeSource?.AddHook(escapeHook);
                Native.RegisterHotKey(keyWindow.Handle, EscapeHotKeyId, 0, Native.VkEscape);
            }
            else
            {
                keyWindow.Activate();
                keyWindow.Focus();
                Application.Current.Deactivated += deactivated;
            }

            var selection = await completion.Task;
            RestoreFocus(stealth, selection, previousForeground);
            return selection;
        }
        finally
        {
            SystemEvents.DisplaySettingsChanged -= displaysChanged;
            Application.Current.Deactivated -= deactivated;
            if (escapeSource is not null)
            {
                Native.UnregisterHotKey(escapeSource.Handle, EscapeHotKeyId);
                escapeSource.RemoveHook(escapeHook);
            }
            foreach (var window in windows) window.Close();
            hidden.Dispose();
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
