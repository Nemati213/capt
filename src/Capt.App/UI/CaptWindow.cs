using System.ComponentModel;
using System.Windows;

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

    public CaptWindow()
    {
        SetResourceReference(StyleProperty, "CaptWindow");
        WindowPlacement.AddCloseShortcut(this);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (IsQuitting) return;
        e.Cancel = true;
        Hide();
    }

    /// <summary>Shows the window in front, restoring it from the taskbar if minimised.</summary>
    public void Present()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        if (ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip)
            WindowPlacement.FitToWorkArea(this);
        Activate();
    }
    
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Если глобальная защита активна, применяем её мгновенно при создании HWND
        Platform.DisplayAffinity.ApplyToWindow(this, Platform.DisplayAffinity.IsGlobalProtectionEnabled);
    }
}
