using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Capt.App.Platform;

namespace Capt.App.UI;

/// <summary>Commands the windows send to the app controller.</summary>
internal interface ICaptCommands
{
    void Perform(Capt.Core.CaptAction action);
    void ShowShortcutGuide();
    void ShowAnswerWindow();
}

/// <summary>
/// A reusable window: closing only hides it, so its state survives until Capt quits.
/// </summary>
internal class CaptWindow : Window
{
    /// <summary>Set while Capt quits, so windows really close.</summary>
    public static bool IsQuitting { get; set; }

    /// <summary>A window is about to appear, or it is already hidden. <see cref="UIElement.IsVisible"/> has the new value.</summary>
    public static event Action? VisibilityChanged;

    public static readonly DependencyProperty UseMicaProperty = DependencyProperty.Register(
        nameof(UseMica), typeof(bool), typeof(CaptWindow),
        new PropertyMetadata(false, (window, _) => ((CaptWindow)window).UpdateBackdrop()));

    public bool UseMica
    {
        get => (bool)GetValue(UseMicaProperty);
        set => SetValue(UseMicaProperty, value);
    }

    internal bool MicaActive { get; private set; }

    public CaptWindow()
    {
        SetResourceReference(StyleProperty, "CaptWindow");
        WindowPlacement.AddCloseShortcut(this);
        IsVisibleChanged += (_, _) =>
        {
            // This runs before Windows shows the window.
            _appearing = IsVisible;
            VisibilityChanged?.Invoke();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        UpdateBackdrop();
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(FillBeforeFirstFrame);
    }

    private bool _appearing;

    /// <summary>
    /// Windows shows a new surface white until WPF draws its first frame, and a large window can take long enough to see
    /// a flash. So the window gets its background as soon as Windows asks for it. WPF itself ignores that request.
    /// </summary>
    private IntPtr FillBeforeFirstFrame(IntPtr window, int message, IntPtr hdc, IntPtr lParam, ref bool handled)
    {
        // Later requests, such as those during resizing, must not paint over the content.
        if (message != Native.WmEraseBackground || !_appearing) return 0;
        _appearing = false;
        // GDI leaves the alpha of black at zero, so the Mica material shows through it.
        var color = MicaActive ? Colors.Black : (Background as SolidColorBrush)?.Color ?? Colors.White;
        Native.SetDCBrushColor(hdc, color.R | color.G << 8 | color.B << 16);
        Native.FillRect(hdc, new Native.Rect { Right = short.MaxValue, Bottom = short.MaxValue }, Native.GetStockObject(Native.DcBrush));
        handled = true;
        return 1;
    }

    private void UpdateBackdrop()
    {
        // WindowPrivacy creates the HWND while hidden. Never create it early for a visual effect.
        if (UseMica == MicaActive || AllowsTransparency || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621)) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0 || HwndSource.FromHwnd(hwnd)?.CompositionTarget is not { } target) return;

        if (UseMica)
        {
            var mica = Native.DwmBackdropMainWindow;
            if (Native.DwmSetWindowAttribute(hwnd, Native.DwmSystemBackdropType, ref mica, sizeof(int)) != 0) return;
            var glass = new Native.Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            if (Native.DwmExtendFrameIntoClientArea(hwnd, glass) == 0)
            {
                // Clear both WPF layers only once the compositor has accepted the backdrop.
                target.BackgroundColor = Colors.Transparent;
                Background = Brushes.Transparent;
                MicaActive = true;
                return;
            }
        }

        // Restore the style's dynamic PanelBrush before removing the native backdrop.
        ClearValue(BackgroundProperty);
        target.BackgroundColor = ((SolidColorBrush)Background).Color;
        MicaActive = false;
        Native.DwmExtendFrameIntoClientArea(hwnd, default);
        var none = Native.DwmBackdropNone;
        Native.DwmSetWindowAttribute(hwnd, Native.DwmSystemBackdropType, ref none, sizeof(int));
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (IsQuitting) return;
        e.Cancel = true;
        Hide();
    }

    /// <summary>Shows the window in front, restoring it from the taskbar if minimised.</summary>
    /// <param name="activate">False leaves the keyboard focus in the program the user works in.</param>
    public void Present(bool activate = true)
    {
        using var guard = activate ? null : new ActivationGuard(this);
        // WPF throws for a maximized window without the focus, even if it is already open and nothing would change.
        var activated = ShowActivated;
        ShowActivated = activate || IsVisible;
        // Windows keeps a hidden window maximized whatever WPF calls it, so the window comes back in the same state.
        var maximized = !ShowActivated && WindowState == WindowState.Maximized;
        if (maximized) WindowState = WindowState.Normal;
        try { if (!Platform.WindowPrivacy.Current.TryShow(this)) return; }
        finally
        {
            ShowActivated = activated;
            if (maximized) WindowState = WindowState.Maximized;
        }
        // WPF does not restore a hidden window, so this comes after the window is shown.
        if (WindowState == WindowState.Minimized)
        {
            if (activate) WindowState = WindowState.Normal;
            // WPF would give the focus to a window that was maximized before it was minimized. Windows itself does not.
            else Native.ShowWindow(new WindowInteropHelper(this).Handle, Native.SwShowNoActivate);
        }
        if (ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip)
            WindowPlacement.FitToWorkArea(this);
        if (activate) Activate();
        else if (!Topmost)
        {
            // Raises the window over other programs without taking the focus from them.
            Topmost = true;
            Topmost = false;
        }
    }
}
