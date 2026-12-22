using Capt.Core;

namespace Capt.App.Platform;

internal static class Monitors
{
    /// <summary>All connected displays in physical pixels.</summary>
    public static IReadOnlyList<MonitorDescriptor> All()
    {
        var monitors = new List<MonitorDescriptor>();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr handle, IntPtr _, ref Native.Rect _, IntPtr _) =>
        {
            if (Describe(handle) is { } monitor) monitors.Add(monitor);
            return true;
        }, IntPtr.Zero);
        return monitors;
    }

    /// <summary>The display under the mouse pointer, or the nearest one.</summary>
    public static MonitorDescriptor? UnderCursor()
    {
        return At(CursorPosition());
    }

    public static MonitorDescriptor? At((int X, int Y) position) =>
        Describe(Native.MonitorFromPoint(new Native.Point { X = position.X, Y = position.Y }, Native.MonitorDefaultToNearest));

    public static MonitorDescriptor? ForWindow(IntPtr handle) =>
        Describe(Native.MonitorFromWindow(handle, Native.MonitorDefaultToNearest));

    public static (int X, int Y) CursorPosition()
    {
        Native.GetCursorPos(out var point);
        return (point.X, point.Y);
    }

    /// <summary>Pointer position recorded with the current window message.</summary>
    public static (int X, int Y) MessagePosition()
    {
        var position = Native.GetMessagePos();
        return ((short)(position & 0xFFFF), (short)(position >> 16));
    }

    private static MonitorDescriptor? Describe(IntPtr handle)
    {
        var info = new Native.MonitorInfoEx { Size = System.Runtime.InteropServices.Marshal.SizeOf<Native.MonitorInfoEx>() };
        if (handle == IntPtr.Zero || !Native.GetMonitorInfo(handle, ref info)) return null;
        return new MonitorDescriptor(info.DeviceName, ToPixelRect(info.Monitor), ToPixelRect(info.WorkArea),
                                     (info.Flags & Native.MonitorInfoPrimary) != 0);
    }

    private static PixelRect ToPixelRect(Native.Rect rect) =>
        new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
}
