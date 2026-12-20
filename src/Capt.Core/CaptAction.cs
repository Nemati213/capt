namespace Capt.Core;

/// <summary>
/// Commands available from the tray menu, the windows and global shortcuts. Settings store names, not ordinals.
/// The order of <see cref="CaptActions.Menu"/> matches the main tray menu.
/// </summary>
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
    Quit,
    ToggleLiveTranscript,
    RemoveLastAttachment,
    ClearBuffer,
    CancelRequest,
    RetryRequest,
    CopyAnswer,
    PickProfile,
    PickSource,
    PickInstruction
}

public static class CaptActions
{
    public static readonly IReadOnlyList<CaptAction> All = Enum.GetValues<CaptAction>();

    /// <summary>Commands with their own row in the main tray menu. The rest sit next to related items.</summary>
    public static readonly IReadOnlyList<CaptAction> Menu = All.Where(a => a <= CaptAction.Quit).ToArray();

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
        CaptAction.ToggleLiveTranscript => "Показать или скрыть расшифровку",
        CaptAction.RemoveLastAttachment => "Убрать последнее вложение",
        CaptAction.ClearBuffer => "Очистить буфер…",
        CaptAction.CancelRequest => "Отменить запрос к ИИ",
        CaptAction.RetryRequest => "Повторить неудачный запрос",
        CaptAction.CopyAnswer => "Копировать ответ ИИ",
        CaptAction.PickProfile => "Выбрать профиль…",
        CaptAction.PickSource => "Выбрать источник записи…",
        CaptAction.PickInstruction => "Выбрать инструкцию для текста…",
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
            CaptAction.ToggleLiveTranscript => session.IsStealthEnabled,
            CaptAction.RemoveLastAttachment => session.LastAttachment is not null,
            CaptAction.ClearBuffer => session.CanClearBuffer,
            CaptAction.CancelRequest => session.CanCancelAnalysis,
            CaptAction.RetryRequest => session.CanRetryAnalysis,
            CaptAction.CopyAnswer => session.Answer is not null,
            CaptAction.PickInstruction => session.IsStealthEnabled || session.IsIdle,
            _ => true
        };
    }
}
