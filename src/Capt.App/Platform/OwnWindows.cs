using System.Diagnostics;

namespace Capt.App.Platform;

/// <summary>
/// Temporarily takes Capt's own windows off the screen so the user, the region picker
/// and Capt's screenshot all see the desktop underneath. Windows keep their state and focus.
/// </summary>
internal sealed class OwnWindows : IDisposable
{
    private readonly List<IntPtr> _cloaked = [];

    private OwnWindows(IEnumerable<IntPtr> except)
    {
        var skip = except.ToHashSet();
        var processId = (uint)Environment.ProcessId;
        Native.EnumWindows((window, _) =>
        {
            Native.GetWindowThreadProcessId(window, out var owner);
            if (owner == processId && Native.IsWindowVisible(window) && !skip.Contains(window)) _cloaked.Add(window);
            return true;
        }, IntPtr.Zero);

        foreach (var window in _cloaked) SetCloak(window, true);
    }

    /// <summary>Cloaks every visible top-level window of this process except <paramref name="except"/>.</summary>
    public static OwnWindows Hide(params IntPtr[] except) => new(except);

    /// <summary>
    /// Windows that stay on screen while the user selects a region, like the macOS menu bar:
    /// the Stealth Capt button shows Wt and InP there. Screenshots still leave them out.
    /// </summary>
    public static HashSet<IntPtr> ShownDuringSelection { get; } = [];

    /// <summary>Waits until the desktop compositor has presented a frame without the cloaked windows.</summary>
    public void WaitForComposition()
    {
        if (_cloaked.Count == 0) return;
        // One flush can return before the frame that dropped the windows; two cover it.
        Native.DwmFlush();
        Native.DwmFlush();
    }

    public void Dispose()
    {
        foreach (var window in _cloaked) SetCloak(window, false);
        _cloaked.Clear();
    }

    private static void SetCloak(IntPtr window, bool cloak)
    {
        var value = cloak ? 1 : 0;
        var result = Native.DwmSetWindowAttribute(window, Native.DwmCloak, ref value, sizeof(int));
        if (result != 0) Debug.WriteLine($"DWM cloak failed for {window}: 0x{result:X8}");
    }
}
