using System.Windows;
using Microsoft.Win32;
using Capt.App.Audio;
using Capt.App.Capture;
using Capt.App.Platform;
using Capt.App.UI;
using Capt.Core;

namespace Capt.App;

/// <summary>
/// Routes commands from the tray, windows and global shortcuts, and owns Capt's windows.
/// Counterpart of CaptApp.swift.
/// </summary>
internal sealed class AppController : ICaptCommands, IDisposable
{
    // Opening the tray menu takes focus from the workspace, so a recent deactivation still counts as focused.
    private const long FocusGraceMilliseconds = 700;

    private readonly ISettingsStore _settings;
    private readonly ThemeManager _themes;
    private readonly WindowGraphics _graphics = new(delay: TimeSpan.FromSeconds(2));
    private readonly CaptureSession _session;
    private readonly RecordingSession _recording;
    private readonly RecordingAnalysis _analysis;
    private readonly Win32Hotkeys _hotkeys = new();
    private readonly SelectionReader _selection = new();
    private readonly GlobalShortcuts _shortcuts;
    private readonly TickerPresenter _ticker;
    private readonly AnswerLineView _answerLineView;
    private readonly StealthAnswerLine _answerLine;
    private readonly CursorIndicator _indicator;
    private readonly QuestionTyping _typing;
    private readonly VoiceQuestion _voice = null!;
    private bool _wasReading;
    private TrayIcon? _tray;
    private WorkspaceWindow? _workspace;
    private AnswerWindow? _answerWindow;
    private SettingsWindow? _settingsWindow;
    private RecordingSourceWindow? _sourceWindow;
    private QuickPickWindow? _picker;
    private readonly CommandFeedbackPresenter _feedback;
    private readonly OutputRouter _outputs;
    private readonly AnswerLineView _liveLine;
    private readonly ProfileDisplay _display;
    private ShortcutGuideWindow? _guide;
    private long _workspaceDeactivatedAt = long.MinValue;

    public AppController()
    {
        _settings = new JsonSettingsStore();
        _themes = new ThemeManager(_settings.Current);
        _recording = new RecordingSession(settings: _settings);
        _recording.SourceRequired += ShowRecordingSources;
        _recording.Changed += ReloadPicker;
        var openRouter = new ProviderConnection(new CredentialKeyStore(), new ChatCompletionClient(ApiProvider.OpenRouter));
        var gemini = new ProviderConnection(new CredentialKeyStore(CredentialKeyStore.GeminiTarget),
                                            new ChatCompletionClient(ApiProvider.Gemini));
        _session = new CaptureSession(_settings, openRouter, gemini, new GdiScreenCapture(), new RegionPicker());
        _analysis = new RecordingAnalysis(_session, _recording, PrepareAnalysisAnswer);
        _ticker = new TickerPresenter(_session);
        _shortcuts = new GlobalShortcuts(_hotkeys, map: _settings.Current.Shortcuts);
        _hotkeys.SetHandler(_shortcuts.Handle);
        _answerLineView = new AnswerLineView(_settings);
        _answerLine = new StealthAnswerLine(_answerLineView, _settings);
        _answerLine.PinChanged += pinned => _shortcuts.SetAnswerPinned(pinned);
        _feedback = new CommandFeedbackPresenter(_settings);
        _indicator = new CursorIndicator(_session, _recording, _settings);
        _typing = new QuestionTyping(new KeyboardTyping(_hotkeys.Owns),
                                     new TypedQuestionView(_settings, () => _answerLineView.Shown, () => _session.MemoryLabel));
        _typing.Ended += (reason, error) =>
        {
            // Speech meant for this question must not be sent as another one.
            _voice.Cancel();
            Report(feedback: true, reason, error);
        };
        _voice = new VoiceQuestion(Microphone.OpenAsync, new VoiceRecognizer(_recording),
            new VoiceStatus(_typing, new TypedQuestionView(_settings, () => _answerLineView.Shown)),
            () => _settings.Current.Shortcuts.Active(ShortcutCommand.For(CaptAction.VoiceQuestion)) is { } key && _hotkeys.IsHeld(key));
        _voice.Failed += problem => Report(feedback: true, problem, error: true);
        _voice.Recognized += AskByVoice;
        _session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CaptureSession.IsSelecting)) _typing.Suspended = _session.IsSelecting;
        };
        _outputs = new OutputRouter(_session, _recording, _settings);
        _outputs.CopyRequested += text =>
        {
            if (!CopyText(text, protect: true)) _indicator.Error();
        };
        _liveLine = new AnswerLineView(_settings, live: true);
        _display = new ProfileDisplay(_outputs, _recording, _settings, _answerLine, _liveLine);
    }

    public CaptureSession Session => _session;

    public void Start()
    {
        WindowPrivacy.RegisterPopups();
        WindowPrivacy.Current.Warning += OnPrivacyWarning;
        WindowPrivacy.Current.Changed += OnPrivacyChanged;
        WindowPrivacy.Current.SetProtection(_settings.Current.EnableCaptureProtection);
        _shortcuts.Start(_session.IsStealthEnabled, OnShortcut, PerformStealthEvent);
        _tray = new TrayIcon(MenuStateNow, Perform, ShowShortcutGuide, ShowAnswerWindow, Reopen,
            _recording, _outputs, _analysis, ResumeContent, DisableProtection);
        SystemEvents.DisplaySettingsChanged += OnSystemChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        Reopen();
        if (!_session.IsStealthEnabled) _ = _session.LoadApiKeyIfNeededAsync();
    }

    private void OnPrivacyWarning(string error)
    {
        // Leave the native window creation/visibility callback before opening a modal warning.
        var protection = WindowPrivacy.Current.Enabled;
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (_quitting || WindowPrivacy.Current.Failure != error) return;
            var text = protection
                ? "Windows не подтвердила защиту от захвата. Окна Capt скрыты. " +
                  "Для повторной проверки выберите «Возобновить показ» в трее."
                : "Windows не подтвердила отключение защиты. Часть окон может остаться скрытой от захвата.";
            MessageBox.Show($"{text}\n\n{error}\nWindows {Environment.OSVersion.Version}", "Capt · Защита окон",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        });
    }

    private void OnPrivacyChanged()
    {
        var hidden = WindowPrivacy.Current.Hidden;
        if (hidden)
        {
            CancelStealthChord();
            _voice.Cancel();
            _typing.Cancel();
            _ticker.Window?.Close();
        }
        _outputs.SetHidden(hidden);
    }

    private void DisableProtection()
    {
        var privacy = WindowPrivacy.Current;
        if (!privacy.Hidden || privacy.Failure is null || !privacy.Enabled) return;
        if (MessageBox.Show("Отключить защиту для всех профилей? После возобновления показа окна Capt " +
                "могут быть видны участникам демонстрации экрана.", "Capt · Защита окон",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _settings.Update(settings => settings.EnableCaptureProtection = false);
        privacy.SetProtection(false);
    }

    private void ResumeContent()
    {
        if (_quitting || !WindowPrivacy.Current.Hidden) return;
        if (WindowPrivacy.Current.Resume()) Reopen();
    }

    private void OnSystemChanged(object? sender, EventArgs e) =>
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            CancelStealthChord();
            var privacy = WindowPrivacy.Current;
            if (!_quitting && privacy.Enabled && !privacy.Hidden) privacy.SetProtection(true);
        });

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        // Typing must not go on after Windows was locked and unlocked.
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            _voice.Cancel();
            _typing.Cancel();
        });
        OnSystemChanged(sender, e);
    }

    private void CancelStealthChord()
    {
        _shortcuts.CancelChord();
        _outputs.HideAnswer();
    }

    private void PrepareAnalysisAnswer()
    {
        if (!_session.IsStealthEnabled) ShowAnswerWindow();
    }

    /// <summary>The answer to a typed question. The user stays in the program where the question was typed.</summary>
    private void PrepareQuietAnswer()
    {
        if (!_session.IsStealthEnabled) PresentAnswer(activate: false);
    }

    private bool CanPerform(CaptAction action) => !_quitting && action switch
    {
        // Hiding must not reveal anything. Stopping the recording and cancelling a request stay available.
        _ when WindowPrivacy.Current.Hidden && action != CaptAction.Quit =>
            (action == CaptAction.ToggleRecording && _recording.Phase == RecordingPhase.Recording) ||
            (action == CaptAction.CancelRequest && _session.CanCancelAnalysis),
        CaptAction.SendTranscript => _recording.CanSend(_session),
        CaptAction.TypeQuestion => !_voice.IsActive && action.IsEnabled(_session),
        CaptAction.SendRecent => !_voice.IsActive && _recording.CanSendRecent(_session),
        CaptAction.VoiceQuestion => _recording.CanRecognizeVoice && !_voice.IsActive && action.IsEnabled(_session),
        CaptAction.CancelRequest => _voice.IsActive || action.IsEnabled(_session),
        CaptAction.ToggleRecording => _recording.CanToggle && action.IsEnabled(_session),
        CaptAction.ToggleLiveTranscript => _outputs.CanShowLive && action.IsEnabled(_session),
        CaptAction.ClearBuffer => action.IsEnabled(_session) ||
            (_recording.CanExcludePending && !_session.IsCapturing && !_session.IsSelecting),
        CaptAction.CopyAnswer => !_session.IsSelecting && CopyableAnswer is not null,
        // The lists open read-only while a recording blocks changes, so the reason is visible.
        CaptAction.PickProfile or CaptAction.PickSource or CaptAction.PickInstruction => !_session.IsSelecting,
        CaptAction.PickOutput => action.IsEnabled(_session),
        CaptAction.ToggleAnswer => _session.IsStealthEnabled
            ? !_session.IsSelecting && !_outputs.Blocked && (_outputs.Selected is not null || _outputs.IsAnswerShown)
            : action.IsEnabled(_session) && CanShowAnswerWindow,
        CaptAction.PreviousAnswer => !_outputs.Blocked && action.IsEnabled(_session) && _outputs.SelectedNumber > 1,
        CaptAction.NextAnswer => !_outputs.Blocked && action.IsEnabled(_session) && _outputs.SelectedNumber is > 0 and var n && n < _outputs.AnswerCount,
        CaptAction.ToggleTicker => action.IsEnabled(_session) || (!_session.IsStealthEnabled && _ticker.Window is not null),
        _ => action.IsEnabled(_session)
    };

    private string? CopyableAnswer => _session.IsStealthEnabled ? _outputs.Selected?.Text ?? _session.Answer : _session.Answer;

    private void ShowRecordingSources()
    {
        if (_quitting || WindowPrivacy.Current.Hidden) return;
        _sourceWindow ??= new RecordingSourceWindow(_recording);
        _sourceWindow.Topmost = _session.IsStealthEnabled;
        _sourceWindow.Present();
    }

    /// <summary>Windows and the tray: their own state already shows the result.</summary>
    public async void Perform(CaptAction action) => await RunAsync(action, feedback: false);

    private void Report(bool feedback, string? text, bool error = false)
    {
        if (!feedback) return;
        if (!_session.IsStealthEnabled) _feedback.Report(text, error);
        else if (error) _indicator.Error();
    }

    private async Task RunAsync(CaptAction action, bool feedback)
    {
        if (!CanPerform(action))
        {
            if (!_quitting) Report(feedback, Unavailable(action), error: true);
            return;
        }
        switch (action)
        {
            case CaptAction.HideContent:
                WindowPrivacy.Current.Hide();
                break;
            case CaptAction.ToggleWindow:
                if (IsWorkspaceFocused && _workspace is not null) _workspace.Hide();
                else ShowWorkspace();
                break;
            case CaptAction.CaptureRegion or CaptAction.CaptureScreen:
                _shortcuts.CancelChord();
                var count = _session.Buffer.Screenshots.Count;
                if (await _session.CaptureAsync(selectRegion: action == CaptAction.CaptureRegion)) ShowWorkspace();
                else if (_session.Buffer.Screenshots.Count > count) _indicator.Snapshot();
                break;
            case CaptAction.RepeatRegion:
                await RepeatRegionAsync(feedback);
                break;
            case CaptAction.Send:
                ShowWorkspace();
                await Queued(feedback, _session.SendAsync(), "Снимок отправлен");
                break;
            case CaptAction.ToggleRecording:
                if (_sourceWindow is { IsVisible: true }) _sourceWindow.Present();
                else
                {
                    var stopping = _recording.Phase == RecordingPhase.Recording;
                    var toggle = _recording.ToggleAsync();
                    if (stopping) Report(feedback, "Запись остановлена. Текст сохраняется");
                    await toggle;
                    if (!stopping && _recording.Phase == RecordingPhase.Recording) Report(feedback, "Запись идёт");
                }
                break;
            case CaptAction.SendTranscript:
                await Queued(feedback, _analysis.SendCurrentAsync(), _recording.Phase == RecordingPhase.Recording
                    ? "Запрос в очереди. Жду распознавания до метки" : "Запрос в очереди",
                    "Нечего отправлять: буфер пуст и новых фраз нет.");
                break;
            case CaptAction.Settings:
                ShowSettings();
                break;
            case CaptAction.SaveKey:
                await _session.SaveApiKeyAsync();
                if (_session.KeyStoreError is not null) ShowSettings();
                break;
            case CaptAction.ToggleStealth:
                if (!_session.IsStealthEnabled && _settings.Current.ReviewProfileOnEntry)
                    ShowSettings(reviewProfile: true);
                else ToggleStealth();
                break;
            case CaptAction.Quit:
                await QuitAsync();
                break;
            case CaptAction.ToggleLiveTranscript:
                _outputs.ToggleLive();
                Report(feedback, _outputs.Live != TextDestination.Hidden ? "Расшифровка показана" : "Расшифровка скрыта. Запись продолжается");
                break;
            case CaptAction.AttachClipboardText:
                var error = ReadClipboardAttachment(_session, Clipboard.GetText);
                if (error is not null) Report(feedback, error, error: true);
                else Report(feedback, $"Текст добавлен · {_session.BufferLabel}");
                break;
            case CaptAction.TakeSelectedText:
                await TakeSelectionAsync(feedback);
                break;
            case CaptAction.TypeQuestion:
                await TypeQuestionAsync(feedback);
                break;
            case CaptAction.VoiceQuestion:
                await _voice.StartAsync();
                break;
            case CaptAction.SendRecent:
                // While a question is being typed, this command sends it together with the recording.
                await Queued(feedback, _analysis.SendRecentAsync(_typing.Finish(), PrepareQuietAnswer),
                    "Запрос в очереди. Жду распознавания последней фразы", "Последние минуты уже отправляются.");
                break;
            case CaptAction.RemoveLastAttachment:
                if (_session.DiscardLast()) Report(feedback, $"Вложение убрано · {_session.BufferLabel}");
                break;
            case CaptAction.ClearBuffer:
                if (ConfirmClearBuffer()) Report(feedback, "Буфер очищен");
                break;
            case CaptAction.CancelRequest when _voice.IsActive:
                _voice.Cancel();
                Report(feedback, "Вопрос голосом отменён");
                break;
            case CaptAction.CancelRequest:
                _analysis.CancelCurrent();
                Report(feedback, "Запрос отменён" + (_session.WaitingCount > 0 ? $". В очереди: {_session.WaitingCount}" : ""));
                break;
            case CaptAction.RetryRequest:
                await Queued(feedback, _analysis.RetryAsync(), "Повтор в очереди");
                break;
            case CaptAction.CopyAnswer:
                if (CopyAnswer()) Report(feedback, "Ответ скопирован");
                else Report(feedback, "Буфер обмена занят другой программой. Повторите позже.", error: true);
                break;
            case CaptAction.ResetFollowUp:
                _session.ResetFollowUp();
                if (_picker?.Kind is CaptAction.PickFollowUp) _picker.Hide();
                Report(feedback, "Контекст уточнений сброшен");
                break;
            case CaptAction.FollowUp1 or CaptAction.FollowUp2 or CaptAction.FollowUp3 or CaptAction.FollowUp4:
                var number = action.FollowUpNumber()!.Value;
                var name = _session.QuickFollowUp(number)?.Name;
                await Queued(feedback, _session.FollowUpAsync(number, PrepareQuietAnswer), $"Уточнение «{name}» в очереди");
                break;
            case CaptAction.ForgetDialog:
                _session.ForgetDialog();
                Report(feedback, "Диалог забыт. Следующий вопрос начнёт новый");
                break;
            case CaptAction.PickFollowUp:
            case CaptAction.PickProfile or CaptAction.PickSource or CaptAction.PickInstruction or CaptAction.PickOutput:
                ShowPicker(action, feedback);
                break;
            case CaptAction.ToggleAnswer:
                Report(feedback, ToggleAnswer() ? "Ответ показан" : "Ответ скрыт");
                break;
            case CaptAction.PreviousAnswer or CaptAction.NextAnswer:
                if (_outputs.Step(action == CaptAction.PreviousAnswer ? -1 : 1))
                    Report(feedback, $"Ответ {_outputs.SelectedNumber} из {_outputs.AnswerCount}");
                break;
            case CaptAction.ToggleTicker:
                Report(feedback, _ticker.Toggle());
                break;
            case CaptAction.SlowerTicker or CaptAction.FasterTicker:
                _session.TickerSpeed += action == CaptAction.FasterTicker ? 6 : -6;
                Report(feedback, $"Скорость бегущей строки {_session.TickerSpeed}");
                break;
        }
    }

    /// <summary>Reports at once whether a request was queued, then waits for it like the original command.</summary>
    private async Task Queued(bool feedback, Task request, string queued, string? nothing = null)
    {
        var pending = !request.IsCompleted;
        if (pending) Report(feedback, queued);
        else if (_session.ErrorMessage is not null)
            Report(feedback, "Запрос не отправлен. Причина видна в окне ответа или в трее.", error: true);
        else if (nothing is not null) Report(feedback, nothing, error: true);
        await request;
        // The answer itself is the result. Only a failure that can be retried needs a word.
        if (pending && _session.ErrorMessage is not null && _session.CanRetryAnalysis)
            Report(feedback, "Запрос не выполнен. Его можно повторить.", error: true);
    }

    private string Unavailable(CaptAction action) => action switch
    {
        _ when _session.IsSelecting => action.UnavailableReason(_session),
        CaptAction.ToggleRecording when _recording.Phase == RecordingPhase.Starting => "Запись запускается. Подождите.",
        CaptAction.ToggleRecording when _recording.IsFinishing =>
            "Запись завершается. Отменить уточнение можно командой «Оставить исходную» в трее.",
        CaptAction.SendTranscript or CaptAction.VoiceQuestion when _recording.Phase == RecordingPhase.Starting => "Запись запускается. Подождите.",
        CaptAction.VoiceQuestion or CaptAction.TypeQuestion or CaptAction.SendRecent when _voice.IsActive =>
            "Вопрос голосом ещё распознаётся. Подождите.",
        CaptAction.VoiceQuestion when !_recording.CanRecognizeVoice => "Модель занята уточнением записи. Подождите.",
        CaptAction.ToggleLiveTranscript when _session.IsStealthEnabled =>
            "Расшифровка появится после начала записи.",
        CaptAction.PreviousAnswer when _outputs.AnswerCount > 0 => "Это самый ранний сохранённый ответ.",
        CaptAction.NextAnswer when _outputs.AnswerCount > 0 => "Это последний ответ.",
        CaptAction.ToggleTicker when _session.IsIdle && _session.ErrorMessage is not null => "Последний запрос завершился ошибкой.",
        _ => action.UnavailableReason(_session)
    };

    /// <summary>Shows the answer where the profile puts it, or hides it. Returns whether it is shown now.</summary>
    private bool ToggleAnswer()
    {
        if (!_session.IsStealthEnabled)
        {
            if (_answerWindow is { IsVisible: true })
            {
                _answerWindow.Hide();
                return false;
            }
            ShowAnswerWindow();
            return true;
        }
        if (_outputs.IsAnswerShown)
        {
            _outputs.HideAnswer();
            return false;
        }
        _outputs.ShowAnswer();
        return true;
    }

    private bool ConfirmClearBuffer()
    {
        var profile = _settings.Current.ActiveProfile.Name;
        var pending = _recording.CanExcludePending ? " Текст записи, которая сейчас завершается, тоже не попадёт в буфер." : "";
        if (!PrivateDialog.Confirm(null, "Capt · Буфер",
                $"Очистить буфер профиля «{profile}»? {_session.BufferLabel}.{pending}\n\n" +
                "WAV и TXT, история и уже назначенные запросы сохранятся.", "Очистить") ||
            !CanPerform(CaptAction.ClearBuffer)) return false;
        if (_recording.CanExcludePending && _recording.CurrentRecording is { } entry) _recording.ExcludeFinal(entry);
        _session.ClearBuffer();
        return true;
    }

    internal static string? ReadClipboardAttachment(CaptureSession session, Func<string> read)
    {
        try
        {
            var text = read();
            if (string.IsNullOrWhiteSpace(text)) return "В буфере обмена нет текста.";
            return session.AttachClipboardText(text) ? null : "Не удалось добавить текст. Повторите позже.";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            return "Буфер обмена занят другой программой. Повторите позже.";
        }
    }

    private async Task TakeSelectionAsync(bool feedback)
    {
        var ticket = _session.RequestSelection();
        if (await _selection.ReadAsync() is not { } read || _quitting) return;
        // The program can answer after an emergency hide, a new capture or a change of profile.
        if (!CanPerform(CaptAction.TakeSelectedText))
            Report(feedback, Unavailable(CaptAction.TakeSelectedText), error: true);
        else if (read.Text is not { } text) Report(feedback, read.Problem, error: true);
        else if (!_session.TakeSelection(ticket, text, PrepareAnalysisAnswer, out var request))
            Report(feedback, "Профиль сменился во время чтения. Повторите команду.", error: true);
        else if (request is not null) await Queued(feedback, request, "Выделенный текст отправлен", "Этот текст уже отправляется.");
        else Report(feedback, $"Выделенный текст добавлен · {_session.BufferLabel}");
    }

    /// <summary>Speech goes into the question being typed. Otherwise it is the whole question.</summary>
    private async void AskByVoice(string question)
    {
        if (_quitting || WindowPrivacy.Current.Hidden) return;
        if (_typing.IsActive) _typing.Insert(question);
        else if (!_session.CanQueueText) Report(feedback: true, Unavailable(CaptAction.VoiceQuestion), error: true);
        else await Queued(feedback: true, _analysis.AskAsync(question, PrepareQuietAnswer), "Вопрос отправлен");
    }

    /// <summary>A shortcut leaves the user in the current program. The tray opens the workspace like other captures.</summary>
    private async Task RepeatRegionAsync(bool feedback)
    {
        _shortcuts.CancelChord();
        var send = _session.AutoSendScreenshots;
        var count = _session.Buffer.Screenshots.Count;
        var normal = await _session.RepeatRegionAsync();
        var added = _session.Buffer.Screenshots.Count > count;
        if (added) _indicator.Snapshot();
        if (normal && !feedback) ShowWorkspace();
        else if (added) Report(feedback, $"Снимок добавлен · {_session.BufferLabel}");
        else if (normal && send) PrepareQuietAnswer();
        else if (!send) Report(feedback, _session.ErrorMessage ?? _session.QueueNotice, error: true);
    }

    /// <summary>The first press starts the typing, the second one sends the question.</summary>
    private async Task TypeQuestionAsync(bool feedback)
    {
        if (!_typing.IsActive)
        {
            // The text above the pointer is the confirmation, so only a failure needs a word.
            if (_typing.Start() is { } problem) Report(feedback, problem, error: true);
        }
        else if (_typing.Finish() is { } question)
            await Queued(feedback, _analysis.AskAsync(question, PrepareQuietAnswer), "Вопрос отправлен");
        else Report(feedback, "Вопрос пуст. Ничего не отправлено");
    }

    private bool CopyAnswer() => CopyableAnswer is { } text && CopyText(text, WindowPrivacy.Current.Enabled);

    internal static DataObject ClipboardData(string text, bool protect)
    {
        var data = new DataObject(DataFormats.UnicodeText, text);
        if (protect)
        {
            // Keep the private answer out of Win+V history and the cloud clipboard; pasting still works.
            data.SetData("CanIncludeInClipboardHistory", new System.IO.MemoryStream(BitConverter.GetBytes(0)));
            data.SetData("CanUploadToCloudClipboard", new System.IO.MemoryStream(BitConverter.GetBytes(0)));
        }
        return data;
    }

    private static bool CopyText(string text, bool protect)
    {
        try
        {
            Clipboard.SetDataObject(ClipboardData(text, protect), copy: true);
            return true;
        }
        catch (System.Runtime.InteropServices.ExternalException) { return false; }
    }

    private bool _pickerFeedback;

    private void ShowPicker(CaptAction kind, bool feedback)
    {
        if (WindowPrivacy.Current.Hidden) return;
        _pickerFeedback = feedback;
        if (_session.IsStealthEnabled) _shortcuts.CancelChord();
        _picker ??= new QuickPickWindow();
        if (kind == CaptAction.PickFollowUp)
        {
            if (_session.GetFollowUpMenu() is not { } menu) return;
            _picker.Open(kind, () => FollowUpChoices(_session, menu, async command =>
            {
                if (!CanPerform(CaptAction.PickFollowUp)) return;
                await Queued(feedback, _session.FollowUpAsync(menu.Id, command, PrepareAnalysisAnswer), "Уточнение в очереди");
            }));
            return;
        }
        if (kind == CaptAction.PickSource && _recording.CanConfigure) _recording.RefreshSources();
        _picker.Open(kind, () => PickerContent(kind), kind == CaptAction.PickSource ? RefreshPickerSources : null);
    }

    internal static QuickPickContent FollowUpChoices(CaptureSession session, FollowUpMenu menu, Action<SystemPrompt> send)
    {
        var current = session.GetFollowUpMenu();
        var valid = current?.Id == menu.Id && current.Commands.Select(p => (p.Id, p.Name, p.Text))
            .SequenceEqual(menu.Commands.Select(p => (p.Id, p.Name, p.Text)));
        return new("Уточнить последний ответ", $"{menu.Provider} · {menu.Model}\n" +
            $"Повторно отправятся вопрос, ответ и вложения. Снимков — {menu.Images}, текстов — {menu.Texts}. Запрос может быть платным.",
            menu.Commands.Select(p => new QuickPickItem(p.Name, p.Text, false, () => send(p))).ToArray(),
            valid ? null : "Ответ или команды изменились. Откройте список заново.");
    }

    private bool RefreshPickerSources()
    {
        if (!_recording.CanConfigure) return false;
        _recording.RefreshSources();
        return true;
    }

    private void ReloadPicker()
    {
        if (_picker is { IsVisible: true }) _picker.Reload();
    }

    private string? ConfigureBlocked => _recording.CanConfigure ? null : _recording.Phase switch
    {
        RecordingPhase.Recording or RecordingPhase.Starting => "Идёт запись. Остановите её, чтобы сменить выбор.",
        _ => "Запись завершается. Дождитесь сохранения текста."
    };

    internal QuickPickContent PickerContent(CaptAction kind)
    {
        var settings = _settings.Current;
        switch (kind)
        {
            case CaptAction.PickProfile:
                return new("Профиль", "Профиль задаёт источник, язык, инструкцию, вывод текста и свой буфер.",
                    settings.Profiles.Select(p => new QuickPickItem(p.Name,
                        $"{p.ProcessName ?? "Источник не выбран"} · {TemplateTitle(p.TemplateId)}",
                        p.Id == settings.ActiveProfileId, () => SelectProfile(p.Id))).ToArray(), ConfigureBlocked);
            case CaptAction.PickSource:
                var preferred = _recording.PreferredProcessName;
                var sources = _recording.AvailableSources.OrderByDescending(s => s.Matches(preferred))
                    .Select(s => new QuickPickItem(s.ProcessName, $"PID {s.Pid}" + (s.Matches(preferred) ? " · из профиля" : ""),
                        _recording.Source?.SameProcess(s) == true, () => SelectSource(s)))
                    .ToArray();
                var hint = sources.Length == 0 ? "Нет приложений со звуком. Запустите воспроизведение и нажмите F5."
                    : preferred is not null && !_recording.AvailableSources.Any(s => s.Matches(preferred))
                        ? $"{preferred} недоступен. Выберите другое приложение. Весь системный звук не записывается."
                        : $"Выбор сохранится в профиле «{settings.ActiveProfile.Name}».";
                return new("Источник записи", hint, sources, ConfigureBlocked);
            case CaptAction.PickOutput:
                var profile = settings.ActiveProfile;
                return new("Место вывода", $"Сохранится в профиле «{profile.Name}». Запись и запросы не прерываются.",
                    OutputRouter.Targets(true).Select(d => (Live: true, Target: d))
                        .Concat(OutputRouter.Targets(false).Select(d => (Live: false, Target: d)))
                        .Select(o => new QuickPickItem($"{(o.Live ? "Расшифровка" : "Ответ ИИ")} · {DestinationTitle(o.Target)}", null,
                            (o.Live ? profile.TranscriptOutput : profile.AnswerOutput).Destination == o.Target,
                            () => SelectOutput(o.Live, o.Target))).ToArray(),
                    _session.IsStealthEnabled ? null : "Место вывода выбирается в Stealth Mode.");
            default:
                var stealth = _session.IsStealthEnabled;
                var current = stealth ? settings.ActiveProfile.TemplateId ?? _session.SelectedTemplate.Id : _session.SelectedTemplate.Id;
                return new(stealth ? "Инструкция профиля" : "Инструкция ручного анализа",
                    stealth ? $"Для текста в профиле «{settings.ActiveProfile.Name}». Снимки используют системный промпт."
                            : "Для расшифровок в обычном режиме. Профили Stealth Mode не меняются.",
                    _session.TranscriptTemplates.Select(t => new QuickPickItem(t.Title,
                        t.Instruction is null ? _session.ActiveSystemPrompt?.Name ?? "Без системного промпта" : null,
                        t.Id == current, () => SelectTemplate(t.Id))).ToArray(),
                    stealth ? ConfigureBlocked : _session.IsIdle ? null : "Дождитесь завершения текущего запроса.");
        }
    }

    private void SelectSource(AudioSource source)
    {
        if (!_recording.CanConfigure) return;
        _recording.Configure(source, _recording.Language);
        Report(_pickerFeedback, $"Источник: {source.ProcessName}");
    }

    private string TemplateTitle(string? id) =>
        _session.TranscriptTemplates.FirstOrDefault(t => t.Id == id)?.Title ?? _session.SelectedTemplate.Title;

    internal static string DestinationTitle(TextDestination destination) => destination switch
    {
        TextDestination.Hidden => "Не показывать",
        TextDestination.Window => "Окно",
        TextDestination.Overlay => "Строка поверх окон",
        TextDestination.CursorCard => "Текст у курсора",
        _ => "Не показывать"
    };

    private void SelectOutput(bool live, TextDestination destination)
    {
        if (!_session.IsStealthEnabled) return;
        _outputs.SetDestination(live, destination);
        Report(_pickerFeedback, $"{(live ? "Расшифровка" : "Ответ ИИ")}: {DestinationTitle(destination).ToLowerInvariant()}");
    }

    private void SelectProfile(Guid id)
    {
        if (!_recording.CanConfigure || !_settings.Current.Profiles.Any(p => p.Id == id)) return;
        if (id == _settings.Current.ActiveProfileId)
        {
            Report(_pickerFeedback, $"Профиль «{_settings.Current.ActiveProfile.Name}» уже выбран");
            return;
        }
        _settings.Update(settings => settings.ActiveProfileId = id);
        _session.RefreshBufferProfile();
        _recording.LoadProfile();
        _indicator.Clear();
        _outputs.ProfileChanged();
        _settingsWindow?.ProfileChangedElsewhere();
        Report(_pickerFeedback, $"Профиль «{_settings.Current.ActiveProfile.Name}»");
    }

    private void SelectTemplate(string id)
    {
        if (_session.TranscriptTemplates.FirstOrDefault(t => t.Id == id) is not { } template) return;
        if (!_session.IsStealthEnabled)
        {
            _session.SelectedTemplate = template;
            if (_session.SelectedTemplate == template) Report(_pickerFeedback, $"Инструкция: {template.Title}");
            return;
        }
        if (!_recording.CanConfigure) return;
        _settings.Update(settings => settings.ActiveProfile.TemplateId = template.Id);
        _settingsWindow?.ProfileChangedElsewhere();
        Report(_pickerFeedback, $"Инструкция профиля: {template.Title}");
    }

    private async void OnShortcut(CaptAction action)
    {
        // A press made before the switch must not run a command that Stealth Mode leaves to the tray menu.
        if (_session.IsStealthEnabled && action.IsMenuOnlyInStealth()) return;
        await RunAsync(action, feedback: true);
    }

    /// <summary>Stealth Mode shortcut events, as in performStealthEvent of CaptApp.swift.</summary>
    private bool PerformStealthEvent(StealthEvent stealthEvent)
    {
        if (WindowPrivacy.Current.Hidden) return false;
        switch (stealthEvent)
        {
            case StealthEvent.ShowAnswer:
                if (!CanPerform(CaptAction.ToggleAnswer)) return false;
                _wasReading = _outputs.IsAnswerShown;
                if (!_wasReading) _outputs.ShowAnswer();
                return _outputs.IsAnswerShown;
            case StealthEvent.HideAnswer(var tap):
                if (!tap || _wasReading) _outputs.HideAnswer();
                break;
            case StealthEvent.Page(var direction):
                _answerLine.Page(direction);
                break;
            case StealthEvent.SetCorner(var direction):
                AnswerPlacement.SetGlobalCorner(_settings, direction);
                break;
            case StealthEvent.Nudge(var direction):
                AnswerPlacement.Nudge(_settings, Desktop.ForegroundAppId(), direction);
                break;
            case StealthEvent.BeginPositioning:
                _outputs.HideAnswer();
                break;
            case StealthEvent.TogglePin:
                if (_outputs.IsAnswerShown) _outputs.HideAnswer();
                else _outputs.ShowAnswer(seconds: 20);
                break;
            case StealthEvent.ExtendPin:
                _outputs.Extend();
                break;
            case StealthEvent.ScrollAnswer:
                _answerLine.StartScrolling();
                break;
            case StealthEvent.AdjustOpacity(var steps):
                _answerLine.AdjustOpacity(steps);
                break;
        }
        return true;
    }

    public void ShowShortcutGuide()
    {
        if (!CanShowShortcutGuide) return;
        _guide ??= new ShortcutGuideWindow(_settings);
        _guide.Present();
    }

    private bool CanShowShortcutGuide => !WindowPrivacy.Current.Hidden && !_session.IsStealthEnabled && !_session.IsSelecting;

    public void ShowAnswerWindow() => PresentAnswer(activate: true);

    private void PresentAnswer(bool activate)
    {
        if (!CanShowAnswerWindow) return;
        _answerWindow ??= new AnswerWindow(_session, _settings, _ticker, this);
        _answerWindow.Present(activate);
    }

    private bool CanShowAnswerWindow => !WindowPrivacy.Current.Hidden && !_session.IsStealthEnabled && !_session.IsSelecting;

    /// <summary>Shows the main window outside Stealth Mode. Also used when Capt is launched again.</summary>
    public void Reopen()
    {
        if (!_session.IsSelecting) ShowWorkspace();
    }

    private void ShowWorkspace()
    {
        if (_session.IsStealthEnabled || WindowPrivacy.Current.Hidden) return;
        if (_workspace is null)
        {
            _workspace = new WorkspaceWindow(_session, this, _settings, _ticker, _recording);
            _workspace.Deactivated += (_, _) => _workspaceDeactivatedAt = Environment.TickCount64;
        }
        _workspace.Present();
    }

    private void ToggleStealth()
    {
        if (!CanPerform(CaptAction.ToggleStealth)) return;
        _session.ToggleStealth();
        _tray?.RefreshMode();
        _feedback.Dismiss();
        _sourceWindow?.Hide();
        _picker?.Hide();
        _shortcuts.SetStealthEnabled(_session.IsStealthEnabled);
        if (_session.IsStealthEnabled)
        {
            _workspace?.Hide();
            _settingsWindow?.Hide();
            _guide?.Hide();
            _answerWindow?.Hide();
            _ticker.Window?.Close();
        }
        else
        {
            _answerLine.Dismiss();
            // A start in Stealth Mode postpones the key until the first request, but the window needs it to offer sending.
            _ = _session.LoadApiKeyIfNeededAsync();
            ShowWorkspace();
        }
    }

    private void ShowSettings(bool reviewProfile = false)
    {
        if (_session.IsStealthEnabled) return;
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(_session, _settings, _recording, _shortcuts);
            _settingsWindow.ThemeChanged += _themes.Refresh;
            _settingsWindow.Hotkeys.Saved += () => _guide?.RefreshShortcuts();
            _settingsWindow.EnterStealth += ToggleStealth;
        }
        if (reviewProfile) _settingsWindow.ProfilesTab.IsSelected = true;
        else _settingsWindow.ProviderTab.IsSelected = true;
        _settingsWindow.Present();
    }

    private bool IsWorkspaceFocused =>
        _workspace is { IsVisible: true } workspace &&
        workspace.WindowState != WindowState.Minimized &&
        (workspace.IsActive || Environment.TickCount64 - _workspaceDeactivatedAt < FocusGraceMilliseconds);

    private MenuState MenuStateNow() => new(
        IsEnabled: CanPerform,
        ShortcutFor: _shortcuts.ShortcutFor,
        Unavailable: _shortcuts.Unavailable,
        IsWorkspaceFocused: IsWorkspaceFocused,
        IsStealthEnabled: _session.IsStealthEnabled,
        CanShowGuide: CanShowShortcutGuide,
        CanShowAnswer: CanShowAnswerWindow,
        CanCancelAnalysis: _session.CanCancelAnalysis,
        RetryLabel: !_quitting && _session.CanRetryAnalysis ? _session.RetryLabel : null,
        AnalysisProgress: _session.AnalysisProgress,
        QueueNotice: _session.QueueNotice,
        BufferLabel: _session.ContextLabel,
        IsStreaming: _session.StreamingAnswer is not null);

    private bool _quitting;

    private async Task QuitAsync()
    {
        if (_quitting) return;
        _quitting = true;
        _voice.Cancel();
        _typing.Cancel();
        _sourceWindow?.Hide();
        _analysis.Dispose();
        _session.StopAnalysis();
        await _recording.FinishAsync();
        CaptWindow.IsQuitting = true;
        Dispose();
        Application.Current.Shutdown();
    }

    public void Dispose()
    {
        _session.StopAnalysis();
        _analysis.Dispose();
        WindowPrivacy.Current.Warning -= OnPrivacyWarning;
        _themes.Dispose();
        _graphics.Dispose();
        WindowPrivacy.Current.Changed -= OnPrivacyChanged;
        SystemEvents.DisplaySettingsChanged -= OnSystemChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _voice.Dispose();
        _typing.Dispose();
        _answerLine.Dismiss();
        _display.Dispose();
        _liveLine.Dispose();
        _outputs.Dispose();
        _answerLineView.Dispose();
        _recording.SourceRequired -= ShowRecordingSources;
        _recording.Changed -= ReloadPicker;
        _indicator.Dispose();
        _feedback.Dispose();
        _ticker.Dispose();
        _shortcuts.Stop();
        _hotkeys.Dispose();
        _tray?.Dispose();
        _tray = null;
        foreach (var window in new Window?[] { _workspace, _settingsWindow, _guide, _answerWindow, _sourceWindow, _picker })
            window?.Close();
    }
}
