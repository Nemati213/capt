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
    PickInstruction,
    ToggleAnswer,
    PreviousAnswer,
    NextAnswer,
    PickOutput,
    ToggleTicker,
    SlowerTicker,
    FasterTicker,
    PickFollowUp,
    ResetFollowUp,
    AttachClipboardText,
    TakeSelectedText,
    TypeQuestion,
    SendRecent,
    RepeatRegion,
    ForgetDialog,
    FollowUp1,
    FollowUp2,
    FollowUp3,
    FollowUp4,
    VoiceQuestion
}

public static class CaptActions
{
    public static readonly IReadOnlyList<CaptAction> All = Enum.GetValues<CaptAction>();

    /// <summary>Commands with their own row in the main tray menu. The rest sit next to related items.</summary>
    public static readonly IReadOnlyList<CaptAction> Menu = All.Where(a => a <= CaptAction.Quit).ToArray();

    /// <summary>Position of a quick follow-up in the profile's list, or null for other commands.</summary>
    public static int? FollowUpNumber(this CaptAction action) =>
        action is >= CaptAction.FollowUp1 and <= CaptAction.FollowUp4 ? action - CaptAction.FollowUp1 + 1 : null;

    public static string Title(this CaptAction action) => action switch
    {
        CaptAction.HideContent => "Скрыть приватный текст",
        CaptAction.ToggleWindow => "Показать окно Capt",
        CaptAction.CaptureRegion => "Снять область",
        CaptAction.CaptureScreen => "Снять экран",
        CaptAction.RepeatRegion => "Снять ту же область",
        CaptAction.Send => "Отправить снимок",
        CaptAction.ToggleRecording => "Начать или остановить запись",
        CaptAction.SendTranscript => "Отправить буфер и новые фразы в ИИ",
        CaptAction.Settings => "Настройки…",
        CaptAction.SaveKey => "Применить изменения ключа",
        CaptAction.ToggleStealth => "Stealth Mode",
        CaptAction.Quit => "Завершить Capt",
        CaptAction.ToggleLiveTranscript => "Показать или скрыть расшифровку",
        CaptAction.AttachClipboardText => "Добавить текст из буфера обмена",
        CaptAction.TakeSelectedText => "Взять выделенный текст",
        CaptAction.TypeQuestion => "Набрать вопрос для ИИ",
        CaptAction.SendRecent => "Отправить последние минуты записи",
        CaptAction.VoiceQuestion => "Спросить голосом, удерживая сочетание",
        CaptAction.RemoveLastAttachment => "Убрать последнее вложение",
        CaptAction.ClearBuffer => "Очистить буфер…",
        CaptAction.CancelRequest => "Отменить запрос к ИИ",
        CaptAction.RetryRequest => "Повторить неудачный запрос",
        CaptAction.CopyAnswer => "Копировать ответ ИИ",
        CaptAction.PickFollowUp => "Уточнить последний ответ…",
        CaptAction.ResetFollowUp => "Сбросить контекст уточнений",
        CaptAction.ForgetDialog => "Забыть диалог",
        CaptAction.PickProfile => "Выбрать профиль…",
        CaptAction.PickSource => "Выбрать источник записи…",
        CaptAction.PickInstruction => "Выбрать инструкцию для текста…",
        CaptAction.ToggleAnswer => "Показать или скрыть ответ ИИ",
        CaptAction.PreviousAnswer => "Предыдущий ответ ИИ",
        CaptAction.NextAnswer => "Следующий ответ ИИ",
        CaptAction.PickOutput => "Выбрать место вывода…",
        CaptAction.ToggleTicker => "Бегущая строка: пуск или пауза",
        CaptAction.SlowerTicker => "Замедлить бегущую строку",
        CaptAction.FasterTicker => "Ускорить бегущую строку",
        _ when action.FollowUpNumber() is { } number => $"Уточнение {number} из списка профиля",
        _ => action.ToString()
    };

    public static string? AlternateKeyLabel(this CaptAction action) => ShortcutCommand.For(action).Fallback?.KeyLabel;
    public static string Shortcut(this CaptAction action) => ShortcutCommand.For(action).Default.ToString();

    /// <summary>In stealth mode this command works from the tray menu only; its shortcut is released.</summary>
    public static bool IsMenuOnlyInStealth(this CaptAction action) =>
        action is CaptAction.Quit;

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
            CaptAction.RepeatRegion => session.CanRepeatRegion,
            CaptAction.Send => session.CanSend,
            CaptAction.SendTranscript or CaptAction.TypeQuestion or CaptAction.SendRecent
                or CaptAction.VoiceQuestion => session.CanQueueText,
            CaptAction.SaveKey => session.CanSaveKey,
            CaptAction.ToggleStealth => session.CanToggleStealth,
            CaptAction.ToggleLiveTranscript => session.IsStealthEnabled,
            CaptAction.AttachClipboardText => session.CanAttachClipboardText,
            CaptAction.TakeSelectedText => session.CanTakeSelection,
            CaptAction.RemoveLastAttachment => session.LastAttachment is not null,
            CaptAction.ClearBuffer => session.CanClearBuffer,
            CaptAction.CancelRequest => session.CanCancelAnalysis,
            CaptAction.RetryRequest => session.CanRetryAnalysis,
            CaptAction.CopyAnswer => session.Answer is not null,
            CaptAction.PickFollowUp => session.CanFollowUp,
            CaptAction.ResetFollowUp => session.HasFollowUpContext,
            CaptAction.ForgetDialog => session.HasMemory,
            _ when action.FollowUpNumber() is { } number => session.CanFollowUp && session.QuickFollowUp(number) is not null,
            CaptAction.PickInstruction => session.IsStealthEnabled || session.IsIdle,
            CaptAction.ToggleAnswer => session.Answer is not null,
            CaptAction.PreviousAnswer or CaptAction.NextAnswer or CaptAction.PickOutput => session.IsStealthEnabled,
            CaptAction.ToggleTicker => !session.IsStealthEnabled && session.IsIdle && session.Answer is not null,
            CaptAction.SlowerTicker or CaptAction.FasterTicker => !session.IsStealthEnabled,
            _ => true
        };
    }

    /// <summary>
    /// Why the command cannot run now and what to do instead. Never includes an answer, a transcript or a key.
    /// The app adds reasons for state it owns, such as the recording and the text outputs.
    /// </summary>
    public static string UnavailableReason(this CaptAction action, CaptureSession session)
    {
        // The four quick follow-ups stop for the same reasons as the list they come from.
        if (action.FollowUpNumber() is { } number)
            return session.CanFollowUp && session.QuickFollowUp(number) is null
                ? $"В профиле нет уточнения с номером {number}." : CaptAction.PickFollowUp.UnavailableReason(session);
        if (session.Activity == CaptureActivity.Selecting) return "Сначала завершите выделение области или нажмите Esc.";
        if (session.IsStealthEnabled && action is CaptAction.ToggleWindow or CaptAction.Settings or CaptAction.SaveKey
                or CaptAction.ToggleTicker or CaptAction.SlowerTicker or CaptAction.FasterTicker)
            return "Недоступно в Stealth Mode. Сначала выключите режим.";
        if (!session.IsStealthEnabled && action is CaptAction.ToggleLiveTranscript or CaptAction.PreviousAnswer
                or CaptAction.NextAnswer or CaptAction.PickOutput)
            return "Работает в Stealth Mode. В обычном режиме текст виден в окне Capt.";
        return action switch
        {
            CaptAction.RepeatRegion when session.LastRegion is null => "Сначала снимите область экрана.",
            CaptAction.CaptureRegion or CaptAction.CaptureScreen or CaptAction.RepeatRegion
                    when session.ScreenshotBufferFull && !session.AutoSendScreenshots =>
                "Лимит снимков исчерпан. Отправьте буфер или уберите снимок.",
            CaptAction.CaptureRegion or CaptAction.CaptureScreen or CaptAction.RepeatRegion => "Снимок сейчас недоступен. Дождитесь окончания захвата.",
            CaptAction.Send when session.Screenshot is null => "Нет выбранного снимка. Сначала сделайте снимок.",
            CaptAction.Send or CaptAction.SendTranscript or CaptAction.TypeQuestion or CaptAction.SendRecent
                    or CaptAction.VoiceQuestion when !session.CanQueueText =>
                "Очередь запросов заполнена. Дождитесь ответа или отмените ожидающие запросы.",
            CaptAction.Send => "Снимок уже отправлен или ключ провайдера не задан.",
            CaptAction.SendTranscript => "Нечего отправлять: буфер пуст и новых фраз нет.",
            CaptAction.SendRecent => "Последние минуты можно отправить только во время записи.",
            CaptAction.TakeSelectedText when session.CanAttachClipboardText =>
                "Очередь запросов заполнена. Дождитесь ответа или отмените ожидающие запросы.",
            CaptAction.AttachClipboardText or CaptAction.TakeSelectedText => "Дождитесь окончания захвата.",
            CaptAction.RemoveLastAttachment => "В буфере нет вложений, которые можно убрать.",
            CaptAction.ClearBuffer => "Буфер уже пуст.",
            CaptAction.CancelRequest => "Нет активного запроса к ИИ.",
            CaptAction.RetryRequest when session.CanRetryAnalysis is false && !session.IsIdle =>
                "Дождитесь завершения очереди, затем повторите.",
            CaptAction.RetryRequest => "Нет неудачного или отменённого запроса для повтора.",
            CaptAction.CopyAnswer or CaptAction.ToggleAnswer or CaptAction.ToggleTicker when !session.IsIdle =>
                "Ответ ещё готовится.",
            CaptAction.CopyAnswer or CaptAction.ToggleAnswer or CaptAction.ToggleTicker or CaptAction.PreviousAnswer
                or CaptAction.NextAnswer => "Ответа пока нет.",
            CaptAction.PickInstruction => "Дождитесь завершения текущего запроса.",
            CaptAction.PickFollowUp when !session.IsIdle => "Дождитесь завершения запросов к ИИ.",
            CaptAction.PickFollowUp when session.HasFollowUpContext && session.CanRetryAnalysis =>
                "Сначала повторите неудачный запрос.",
            CaptAction.PickFollowUp when session.HasFollowUpContext => "Проверьте команды уточнения в профиле.",
            CaptAction.PickFollowUp or CaptAction.ResetFollowUp => "Нет готового ответа для уточнения.",
            CaptAction.ForgetDialog when !session.KeepsDialog => "Память диалога выключена в профиле.",
            CaptAction.ForgetDialog => "В памяти диалога пока ничего нет.",
            CaptAction.ToggleStealth => "Дождитесь завершения запросов к ИИ.",
            CaptAction.SaveKey => "Ключ не изменился.",
            _ => "Команда сейчас недоступна."
        };
    }
}
