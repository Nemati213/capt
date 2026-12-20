namespace Capt.Core;

/// <summary>Commands available from the tray menu, the windows and global shortcuts. Order matches the menu.</summary>
public enum CaptAction
{
    HideContent,
    ToggleWindow,
    CaptureRegion,
    CaptureScreen,
    Send,
    ToggleRecording,
    SendTranscript,
    Settings,
    SaveKey,
    ToggleStealth,
    Quit
}

public static class CaptActions
{
    public static readonly IReadOnlyList<CaptAction> All = Enum.GetValues<CaptAction>();

    public static string Title(this CaptAction action) => action switch
    {
        CaptAction.HideContent => "Скрыть приватный текст",
        CaptAction.ToggleWindow => "Показать окно Capt",
        CaptAction.CaptureRegion => "Снять область",
        CaptAction.CaptureScreen => "Снять экран",
        CaptAction.Send => "Отправить снимок",
        CaptAction.ToggleRecording => "Начать или остановить запись",
        CaptAction.SendTranscript => "Отправить буфер и новые фразы в ИИ",
        CaptAction.Settings => "Настройки…",
        CaptAction.SaveKey => "Применить изменения ключа",
        CaptAction.ToggleStealth => "Stealth Mode",
        CaptAction.Quit => "Завершить Capt",
        _ => action.ToString()
    };

    public static string? AlternateKeyLabel(this CaptAction action) => ShortcutCommand.For(action).Fallback?.KeyLabel;
    public static string Shortcut(this CaptAction action) => ShortcutCommand.For(action).Default.ToString();

    /// <summary>In stealth mode these commands work from the tray menu only; their shortcuts are released.</summary>
    public static bool IsMenuOnlyInStealth(this CaptAction action) =>
        action is CaptAction.ToggleStealth or CaptAction.Quit;

    /// <summary>Whether the command may run now. Mirrors the macOS menu validation.</summary>
    public static bool IsEnabled(this CaptAction action, CaptureSession session)
    {
        if (action == CaptAction.HideContent) return true;
        if (session.Activity == CaptureActivity.Selecting) return action == CaptAction.Quit;
        if (session.IsStealthEnabled &&
            action is CaptAction.ToggleWindow or CaptAction.Settings or CaptAction.SaveKey)
            return false;

        return action switch
        {
            CaptAction.CaptureRegion or CaptAction.CaptureScreen => session.CanCapture,
            CaptAction.Send => session.CanSend,
            CaptAction.SendTranscript => session.CanQueueText,
            CaptAction.SaveKey => session.CanSaveKey,
            CaptAction.ToggleStealth => session.CanToggleStealth,
            _ => true
        };
    }
}
