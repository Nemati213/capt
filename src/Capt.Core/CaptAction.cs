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
    /// <summary>Modifier prefix of every Capt shortcut. Replaces ⇧⌘ of the macOS version.</summary>
    public const string Prefix = "Ctrl+Alt+";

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

    /// <summary>Key after the prefix, as shown to the user.</summary>
    public static string KeyLabel(this CaptAction action) => action switch
    {
        CaptAction.HideContent => "V",
        CaptAction.ToggleWindow => "O",
        CaptAction.CaptureRegion => "R",
        CaptAction.CaptureScreen => "S",
        CaptAction.Send => "Enter",
        CaptAction.ToggleRecording => "B",
        CaptAction.SendTranscript => "G",
        CaptAction.Settings => ",",
        CaptAction.SaveKey => "K",
        CaptAction.ToggleStealth => "T",
        CaptAction.Quit => "U",
        _ => ""
    };

    /// <summary>Fallback key when the primary capture shortcut is taken by another app.</summary>
    public static string? AlternateKeyLabel(this CaptAction action) => action switch
    {
        CaptAction.CaptureRegion => "E",
        CaptAction.CaptureScreen => "D",
        _ => null
    };

    public static string Shortcut(this CaptAction action) => Prefix + action.KeyLabel();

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
