using System.IO;
using System.Runtime.InteropServices;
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

    /// <summary>
    /// Whether the program runs with higher rights than Capt, for example as administrator. Windows then hides its keys
    /// from Capt. A program that refuses to answer counts as such.
    /// </summary>
    public static bool HasHigherRights(uint processId) =>
        processId != 0 && processId != (uint)Environment.ProcessId && !(IntegrityOf(processId) <= OwnIntegrity.Value);

    private static readonly Lazy<int?> OwnIntegrity = new(() => IntegrityOf((uint)Environment.ProcessId));

    private static int? IntegrityOf(uint processId)
    {
        var process = Native.OpenProcess(Native.ProcessQueryLimitedInformation, false, processId);
        if (process == IntPtr.Zero) return null;
        var token = IntPtr.Zero;
        var label = Marshal.AllocHGlobal(256);
        try
        {
            if (!Native.OpenProcessToken(process, Native.TokenQuery, out token) ||
                !Native.GetTokenInformation(token, Native.TokenIntegrityLevel, label, 256, out _)) return null;
            // TOKEN_MANDATORY_LABEL starts with a pointer to the SID. Its last part is the level.
            var sid = Marshal.ReadIntPtr(label);
            var parts = Marshal.ReadByte(Native.GetSidSubAuthorityCount(sid));
            return Marshal.ReadInt32(Native.GetSidSubAuthority(sid, (uint)parts - 1));
        }
        finally
        {
            Marshal.FreeHGlobal(label);
            if (token != IntPtr.Zero) Native.CloseHandle(token);
            Native.CloseHandle(process);
        }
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
                                         Marshal.SizeOf<Native.Rect>()) != 0 &&
            !Native.GetWindowRect(window, out rect))
            return default;
        return new PixelRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }
}
