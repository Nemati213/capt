using System.ComponentModel;
using System.Runtime.InteropServices;
using Capt.Core;

namespace Capt.App.Platform;

/// <summary>
/// A plain topmost Win32 popup of one opacity, drawn with GDI. It opens within a few frames and takes no graphics
/// memory in this process, unlike a transparent WPF window of the size of a display. Use it from the UI thread.
/// </summary>
internal abstract class NativeWindow : IDisposable
{
    private const string ClassName = "CaptNativeWindow";
    private static readonly Dictionary<IntPtr, NativeWindow> Open = [];
    // Windows keeps a raw pointer to the procedure, so the delegate must live as long as the process.
    private static readonly Native.WindowProcedure Procedure = Dispatch;
    private static bool _registered;

    protected NativeWindow(string title, PixelRect bounds, byte alpha, int extendedStyle, IntPtr owner = default)
    {
        if (!_registered)
        {
            var description = new Native.WindowClass
            {
                Procedure = Marshal.GetFunctionPointerForDelegate(Procedure),
                ClassName = ClassName
            };
            if (Native.RegisterClass(description) == 0) throw new Win32Exception();
            _registered = true;
        }
        Bounds = bounds;
        Handle = Native.CreateWindowEx(
            extendedStyle | Native.WsExLayered | Native.WsExTopmost | Native.WsExToolWindow, ClassName, title,
            Native.WsPopup, bounds.X, bounds.Y, bounds.Width, bounds.Height, owner, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (Handle == IntPtr.Zero) throw new Win32Exception();
        Open[Handle] = this;
        Native.SetLayeredWindowAttributes(Handle, 0, alpha, Native.LwaAlpha);
    }

    public IntPtr Handle { get; private set; }

    /// <summary>Position in physical pixels.</summary>
    protected PixelRect Bounds { get; }

    /// <summary>Shows the window without focus, after the protection check that every Capt window passes.</summary>
    public bool TryShow() => WindowPrivacy.Current.TryShow(Handle, Show, () =>
    {
        Hide();
        OnContentHidden();
    });

    private void Show()
    {
        Native.ShowWindow(Handle, Native.SwShowNoActivate);
        Native.UpdateWindow(Handle);
    }

    public void Hide() => Native.ShowWindow(Handle, Native.SwHide);

    /// <summary>Capt has just hidden all of its content.</summary>
    protected virtual void OnContentHidden() { }

    /// <summary>Draws the window. Write every pixel once, so a half-drawn frame never reaches the screen.</summary>
    protected abstract void Paint(IntPtr hdc);

    /// <summary>Returns null for a message that Windows should handle.</summary>
    protected virtual IntPtr? OnMessage(uint message, IntPtr wParam, IntPtr lParam) => null;

    private static IntPtr Dispatch(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        // Messages also arrive while the window is being created and destroyed.
        if (!Open.TryGetValue(window, out var target)) return Native.DefWindowProc(window, message, wParam, lParam);
        switch (message)
        {
            case Native.WmEraseBackground:
                return 1;
            case Native.WmPaint:
                var hdc = Native.BeginPaint(window, out var paint);
                target.Paint(hdc);
                Native.EndPaint(window, paint);
                return 0;
            default:
                return target.OnMessage(message, wParam, lParam)
                    ?? Native.DefWindowProc(window, message, wParam, lParam);
        }
    }

    public virtual void Dispose()
    {
        if (Handle == IntPtr.Zero) return;
        WindowPrivacy.Current.Forget(Handle);
        Open.Remove(Handle);
        Native.DestroyWindow(Handle);
        Handle = IntPtr.Zero;
    }
}
