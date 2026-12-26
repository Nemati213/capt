using System.Windows;
using System.Windows.Interop;

namespace Capt.App.Platform;

/// <summary>
/// Keeps Windows from giving the focus to a window while it appears. Windows Server 2025 does that even with
/// SW_SHOWNOACTIVATE, when the window was maximized, then minimized and hidden. Use from the UI thread.
/// </summary>
internal sealed class ActivationGuard : IDisposable
{
    // Windows does not keep the callback alive.
    private readonly Native.KeyboardHook _callback;
    private readonly IntPtr _hook;

    public ActivationGuard(Window window)
    {
        // The window may get its handle only while it is being shown.
        _callback = (code, target, data) => code == Native.HookActivate && target == new WindowInteropHelper(window).Handle
            ? 1 : Native.CallNextHookEx(0, code, target, data);
        _hook = Native.SetWindowsHookEx(Native.HookWindowEvents, _callback, 0, Native.GetCurrentThreadId());
    }

    public void Dispose()
    {
        if (_hook != 0) Native.UnhookWindowsHookEx(_hook);
    }
}
