using System.IO;
using System.Text;
using Capt.Core;

namespace Capt.App.Platform;

/// <summary>What is on the desktop around the Stealth answer line: DPI, the app in front, full-screen windows.</summary>
internal static class Desktop
{
    /// <summary>Pixels per device-independent unit on the display, such as 1.5 at 150%.</summary>
    public static double Scale(MonitorDescriptor monitor)
    {
        var bounds = monitor.Bounds;
        var center = new Native.Point { X = bounds.X + bounds.Width / 2, Y = bounds.Y + bounds.Height / 2 };
        var handle = Native.MonitorFromPoint(center, Native.MonitorDefaultToNearest);
        return Native.GetDpiForMonitor(handle, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1;
    }

    /// <summary>
    /// Executable name of the app in front, such as <c>chrome.exe</c>. It keys the per-app line position,
    /// like the bundle ID on macOS. Empty when unknown.
    /// </summary>
    public static string ForegroundAppId() => AppIdOf(Native.GetForegroundWindow());

    public static uint ProcessOf(IntPtr window)
    {
        if (window == IntPtr.Zero) return 0;
        Native.GetWindowThreadProcessId(window, out var processId);
        return processId;
    }

    private static string AppIdOf(IntPtr window)
    {
        var processId = ProcessOf(window);
        if (processId == 0) return "";
        var process = Native.OpenProcess(Native.ProcessQueryLimitedInformation, false, processId);
        if (process == IntPtr.Zero) return "";
        try
        {
            var name = new StringBuilder(1024);
            var size = name.Capacity;
            return Native.QueryFullProcessImageName(process, 0, name, ref size)
                ? Path.GetFileName(name.ToString(0, size)).ToLowerInvariant()
                : "";
        }
        finally
        {
            Native.CloseHandle(process);
        }
    }

    /// <summary>Whether an app window covers the whole display. See <see cref="AnswerPlacement.HasFullScreenWindow"/>.</summary>
    public static bool HasFullScreenWindow(PixelRect display)
    {
        var windows = new List<PixelRect>();
        var ownProcess = (uint)Environment.ProcessId;
        // EnumWindows walks top-level windows from front to back.
        Native.EnumWindows((window, _) =>
        {
            if (IsAppWindow(window, ownProcess) && Frame(window) is { IsEmpty: false } frame) windows.Add(frame);
            return true;
        }, IntPtr.Zero);
        return AnswerPlacement.HasFullScreenWindow(windows, display);
    }

    private static readonly HashSet<string> ShellClasses =
        ["Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"];

    private static bool IsAppWindow(IntPtr window, uint ownProcess)
    {
        if (!Native.IsWindowVisible(window) || Native.IsIconic(window) || ProcessOf(window) == ownProcess) return false;
        // Suspended UWP apps and windows on other virtual desktops are cloaked.
        if (Native.DwmGetWindowAttribute(window, Native.DwmCloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;
        if ((Native.GetWindowLongPtr(window, Native.GwlExStyle).ToInt64() & Native.WsExToolWindow) != 0) return false;
        // The desktop and the taskbar are not app windows, like excludeDesktopElements on macOS.
        var name = new StringBuilder(64);
        Native.GetClassName(window, name, name.Capacity);
        return !ShellClasses.Contains(name.ToString());
    }

    private static PixelRect Frame(IntPtr window)
    {
        // The extended frame leaves out the invisible resize borders.
        if (Native.DwmGetWindowAttribute(window, Native.DwmExtendedFrameBounds, out Native.Rect rect,
                                         System.Runtime.InteropServices.Marshal.SizeOf<Native.Rect>()) != 0 &&
            !Native.GetWindowRect(window, out rect))
            return default;
        return new PixelRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }
}

/// <summary>The primary taskbar, where the Stealth Capt button sits next to the notification area.</summary>
internal static class Taskbar
{
    /// <summary>Null when the taskbar is missing, hidden or set to hide automatically.</summary>
    public static (IntPtr Handle, PixelRect Bounds, PixelRect? NotifyArea)? Primary()
    {
        var handle = Native.FindWindow("Shell_TrayWnd", null);
        if (handle == IntPtr.Zero || !Native.IsWindowVisible(handle)) return null;
        var state = new Native.AppBarData { Size = System.Runtime.InteropServices.Marshal.SizeOf<Native.AppBarData>() };
        if ((Native.SHAppBarMessage(Native.AbmGetState, ref state) & Native.AbsAutoHide) != 0) return null;
        if (!Native.GetWindowRect(handle, out var bar)) return null;
        PixelRect? notify = null;
        var tray = Native.FindWindowEx(handle, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray != IntPtr.Zero && Native.IsWindowVisible(tray) && Native.GetWindowRect(tray, out var area))
            notify = ToPixelRect(area);
        return (handle, ToPixelRect(bar), notify);
    }

    private static PixelRect ToPixelRect(Native.Rect rect) =>
        new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
}

/// <summary>
/// Reports when another app comes to the front. Uses an out-of-context WinEvent hook, so nothing is injected
/// into other processes and no keyboard hook is installed. Create and use on the UI thread.
/// </summary>
internal sealed class ForegroundWatcher : IDisposable
{
    private readonly Native.WinEventProc _callback; // Kept alive while the hook exists.
    private readonly Action _onAppChanged;
    private IntPtr _hook;
    private uint _lastProcess;

    public ForegroundWatcher(Action onAppChanged)
    {
        _onAppChanged = onAppChanged;
        _callback = OnForegroundChanged;
        _lastProcess = Desktop.ProcessOf(Native.GetForegroundWindow());
        _hook = Native.SetWinEventHook(Native.EventSystemForeground, Native.EventSystemForeground, IntPtr.Zero,
                                       _callback, 0, 0, Native.WinEventOutOfContext);
    }

    private void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId,
                                     uint thread, uint time)
    {
        var process = Desktop.ProcessOf(window);
        // Switching windows inside one app is not an app switch, as on macOS.
        if (process == 0 || process == _lastProcess) return;
        _lastProcess = process;
        _onAppChanged();
    }

    public void Dispose()
    {
        if (_hook == IntPtr.Zero) return;
        Native.UnhookWinEvent(_hook);
        _hook = IntPtr.Zero;
    }
}
