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
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        UpdateBackdrop();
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
        if (WindowState == WindowState.Minimized)
        {
            // Restoring a visible window would activate it.
            if (!activate) Hide();
            WindowState = WindowState.Normal;
        }
        var activated = ShowActivated;
        ShowActivated = activate;
        try { if (!Platform.WindowPrivacy.Current.TryShow(this)) return; }
        finally { ShowActivated = activated; }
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
