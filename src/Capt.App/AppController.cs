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
    private readonly CaptureSession _session;
    private readonly RecordingSession _recording;
    private readonly RecordingAnalysis _analysis;
    private readonly Win32Hotkeys _hotkeys = new();
    private readonly GlobalShortcuts _shortcuts;
    private readonly TickerPresenter _ticker;
    private readonly AnswerLineView _answerLineView;
    private readonly StealthAnswerLine _answerLine;
    private readonly StatusButton _statusButton;
    private StatusButtonWindow? _statusWindow;
    private ForegroundWatcher? _foreground;
    private TrayIcon? _tray;
    private WorkspaceWindow? _workspace;
    private AnswerWindow? _answerWindow;
    private SettingsWindow? _settingsWindow;
    private RecordingSourceWindow? _sourceWindow;
    private QuickPickWindow? _picker;
    private readonly OutputRouter _outputs;
    private readonly AnswerLineView _liveLine;
    private readonly ProfileDisplay _display;
    private ShortcutGuideWindow? _guide;
    private long _workspaceDeactivatedAt = long.MinValue;

    public AppController()
    {
        _settings = new JsonSettingsStore();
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
        _statusButton = new StatusButton(_session, _settings);
        _outputs = new OutputRouter(_session, _recording, _settings);
        _liveLine = new AnswerLineView(_settings, live: true);
        _display = new ProfileDisplay(_outputs, _recording, _settings, _statusButton, _answerLine, _liveLine);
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
            _statusButton.Toggle, _recording, _outputs, _analysis, ResumeContent, DisableProtection);
        // The Capt button on the taskbar is the macOS status item. The tray icon repeats the status code,
        // with the same opacity, for when the button cannot show (auto-hiding or missing taskbar).
        _statusWindow = new StatusButtonWindow(_statusButton, _session, () => _tray?.ShowMenu(), _recording);
        _statusButton.Changed += () => _tray?.SetStatus(_session.StealthStatus, _statusButton.Opacity);
        // Like macOS: switching apps, displays or the session closes the answer line and ends a pin.
        _foreground = new ForegroundWatcher(CancelStealthChord);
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
            _ticker.Window?.Close();
        }
        _outputs.SetHidden(hidden);
        _statusWindow?.Refresh();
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

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e) => OnSystemChanged(sender, e);

    private void CancelStealthChord()
    {
        _shortcuts.CancelChord();
        _answerLine.Dismiss();
    }

    private void PrepareAnalysisAnswer()
    {
        if (_session.IsStealthEnabled) CancelStealthChord();
        else ShowAnswerWindow();
    }

    private bool CanPerform(CaptAction action) => !_quitting && action switch
    {
        // Hiding must not reveal anything. Stopping the recording and cancelling a request stay available.
        _ when WindowPrivacy.Current.Hidden && action != CaptAction.Quit =>
            (action == CaptAction.ToggleRecording && _recording.Phase == RecordingPhase.Recording) ||
            (action == CaptAction.CancelRequest && _session.CanCancelAnalysis),
        CaptAction.SendTranscript => _recording.CanSend(_session),
        CaptAction.ToggleRecording => _recording.CanToggle && action.IsEnabled(_session),
        CaptAction.ToggleLiveTranscript => _outputs.CanShowLive && action.IsEnabled(_session),
        CaptAction.ClearBuffer => action.IsEnabled(_session) ||
            (_recording.CanExcludePending && !_session.IsCapturing && !_session.IsSelecting),
        CaptAction.CopyAnswer => !_session.IsSelecting && CopyableAnswer is not null,
        // The lists open read-only while a recording blocks changes, so the reason is visible.
        CaptAction.PickProfile or CaptAction.PickSource or CaptAction.PickInstruction => !_session.IsSelecting,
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

    public async void Perform(CaptAction action)
    {
        if (!CanPerform(action)) return;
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
                _answerLine.Dismiss();
                if (await _session.CaptureAsync(selectRegion: action == CaptAction.CaptureRegion)) ShowWorkspace();
                break;
            case CaptAction.Send:
                ShowWorkspace();
                await _session.SendAsync();
                break;
            case CaptAction.ToggleRecording:
                if (_sourceWindow is { IsVisible: true }) _sourceWindow.Present();
                else await _recording.ToggleAsync();
                break;
            case CaptAction.SendTranscript:
                await _analysis.SendCurrentAsync();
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
                break;
            case CaptAction.RemoveLastAttachment:
                _session.DiscardLast();
                break;
            case CaptAction.ClearBuffer:
                ConfirmClearBuffer();
                break;
            case CaptAction.CancelRequest:
                _analysis.CancelCurrent();
                break;
            case CaptAction.RetryRequest:
                await _analysis.RetryAsync();
                break;
            case CaptAction.CopyAnswer:
                CopyAnswer();
                break;
            case CaptAction.PickProfile or CaptAction.PickSource or CaptAction.PickInstruction:
                ShowPicker(action);
                break;
        }
    }

    private void ConfirmClearBuffer()
    {
        var profile = _settings.Current.ActiveProfile.Name;
        var pending = _recording.CanExcludePending ? " Текст записи, которая сейчас завершается, тоже не попадёт в буфер." : "";
        if (!PrivateDialog.Confirm(null, "Capt · Буфер",
                $"Очистить буфер профиля «{profile}»? {_session.BufferLabel}.{pending}\n\n" +
                "WAV и TXT, история и уже назначенные запросы сохранятся.", "Очистить") ||
            !CanPerform(CaptAction.ClearBuffer)) return;
        if (_recording.CanExcludePending && _recording.CurrentRecording is { } entry) _recording.ExcludeFinal(entry);
        _session.ClearBuffer();
    }

    private void CopyAnswer()
    {
        if (CopyableAnswer is not { } text) return;
        var data = new DataObject(DataFormats.UnicodeText, text);
        if (WindowPrivacy.Current.Enabled)
        {
            // Keep the private answer out of Win+V history and the cloud clipboard; pasting still works.
            data.SetData("CanIncludeInClipboardHistory", new System.IO.MemoryStream(BitConverter.GetBytes(0)));
            data.SetData("CanUploadToCloudClipboard", new System.IO.MemoryStream(BitConverter.GetBytes(0)));
        }
        try { Clipboard.SetDataObject(data, copy: true); }
        catch (System.Runtime.InteropServices.ExternalException) { /* Another application holds the clipboard. */ }
    }

    private void ShowPicker(CaptAction kind)
    {
        if (WindowPrivacy.Current.Hidden) return;
        if (_session.IsStealthEnabled) CancelStealthChord();
        _picker ??= new QuickPickWindow();
        if (kind == CaptAction.PickSource && _recording.CanConfigure) _recording.RefreshSources();
        _picker.Open(kind, () => PickerContent(kind), kind == CaptAction.PickSource ? RefreshPickerSources : null);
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
                        _recording.Source?.SameProcess(s) == true, () => _recording.Configure(s, _recording.Language)))
                    .ToArray();
                var hint = sources.Length == 0 ? "Нет приложений со звуком. Запустите воспроизведение и нажмите F5."
                    : preferred is not null && !_recording.AvailableSources.Any(s => s.Matches(preferred))
                        ? $"{preferred} недоступен. Выберите другое приложение. Весь системный звук не записывается."
                        : $"Выбор сохранится в профиле «{settings.ActiveProfile.Name}».";
                return new("Источник записи", hint, sources, ConfigureBlocked);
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

    private string TemplateTitle(string? id) =>
        _session.TranscriptTemplates.FirstOrDefault(t => t.Id == id)?.Title ?? _session.SelectedTemplate.Title;

    private void SelectProfile(Guid id)
    {
        if (!_recording.CanConfigure || id == _settings.Current.ActiveProfileId ||
            !_settings.Current.Profiles.Any(p => p.Id == id)) return;
        _settings.Update(settings => settings.ActiveProfileId = id);
        _session.RefreshBufferProfile();
        _recording.LoadProfile();
        _outputs.ProfileChanged();
        _settingsWindow?.ProfileChangedElsewhere();
    }

    private void SelectTemplate(string id)
    {
        if (_session.TranscriptTemplates.FirstOrDefault(t => t.Id == id) is not { } template) return;
        if (!_session.IsStealthEnabled)
        {
            _session.SelectedTemplate = template;
            return;
        }
        if (!_recording.CanConfigure) return;
        _settings.Update(settings => settings.ActiveProfile.TemplateId = template.Id);
        _settingsWindow?.ProfileChangedElsewhere();
    }

    private void OnShortcut(CaptAction action)
    {
        // Shortcuts of menu-only commands stay released in Stealth Mode.
        if (_session.IsStealthEnabled && action.IsMenuOnlyInStealth()) return;
        Perform(action);
    }

    /// <summary>Stealth Mode shortcut events, as in performStealthEvent of CaptApp.swift.</summary>
    private bool PerformStealthEvent(StealthEvent stealthEvent)
    {
        if (WindowPrivacy.Current.Hidden) return false;
        switch (stealthEvent)
        {
            case StealthEvent.AnswerShortcutPressed:
                // Manual reading cancels the automatic pass of the answer through the Capt button.
                _statusButton.CancelAutoStart();
                break;
            case StealthEvent.ShowAnswer:
                // Returning false keeps the chord from starting.
                return ReadyAnswer is { } preview && _answerLine.BeginPreview(preview);
            case StealthEvent.HideAnswer:
                _answerLine.EndPreview();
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
                _answerLine.Dismiss();
                break;
            case StealthEvent.TogglePin:
                if (ReadyAnswer is not { } pinned) return false;
                _answerLine.TogglePin(pinned);
                break;
            case StealthEvent.ExtendPin:
                _answerLine.ExtendPin();
                break;
            case StealthEvent.ScrollAnswer:
                _answerLine.StartScrolling();
                break;
            case StealthEvent.AdjustOpacity(var steps):
                _answerLine.AdjustOpacity(steps);
                break;
            case StealthEvent.ToggleMenuAnswer:
                _statusButton.Toggle();
                break;
            case StealthEvent.AdjustMenuOpacity(var steps):
                _statusButton.AdjustOpacity(steps);
                break;
            case StealthEvent.AdjustMenuWidth(var steps):
                _statusButton.AdjustWidth(steps);
                break;
            case StealthEvent.AdjustMenuSpeed(var steps):
                _statusButton.AdjustSpeed(steps);
                break;
        }
        return true;
    }

    /// <summary>The answer the line may show: Stealth Mode, nothing in progress, and an answer is there.</summary>
    private string? ReadyAnswer =>
        _session is { IsStealthEnabled: true, IsIdle: true } ? _outputs.Selected?.Caption ?? _session.Answer : null;

    public void ShowShortcutGuide()
    {
        if (!CanShowShortcutGuide) return;
        _guide ??= new ShortcutGuideWindow(_settings);
        _guide.Present();
    }

    private bool CanShowShortcutGuide => !WindowPrivacy.Current.Hidden && !_session.IsStealthEnabled && !_session.IsSelecting;

    public void ShowAnswerWindow()
    {
        if (!CanShowAnswerWindow) return;
        _answerWindow ??= new AnswerWindow(_session, _settings, _ticker);
        _answerWindow.Present();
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
        _tray?.SetStatus(_session.StealthStatus, _statusButton.Opacity);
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
        else _answerLine.Dismiss();
    }

    private void ShowSettings(bool reviewProfile = false)
    {
        if (_session.IsStealthEnabled) return;
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(_session, _settings, _recording, _shortcuts);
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
        BufferLabel: _session.BufferLabel,
        CanScrollAnswer: _statusButton.AvailableAnswer is not null,
        IsAnswerScrolling: _statusButton.ScrollingText is not null,
        MenuAnswerShortcut: _shortcuts.MenuAnswerShortcut);

    private bool _quitting;

    private async Task QuitAsync()
    {
        if (_quitting) return;
        _quitting = true;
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
        WindowPrivacy.Current.Changed -= OnPrivacyChanged;
        SystemEvents.DisplaySettingsChanged -= OnSystemChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _foreground?.Dispose();
        _foreground = null;
        _answerLine.Dismiss();
        _display.Dispose();
        _liveLine.Dispose();
        _outputs.Dispose();
        _answerLineView.Dispose();
        _recording.SourceRequired -= ShowRecordingSources;
        _recording.Changed -= ReloadPicker;
        _statusWindow?.Close();
        _statusWindow = null;
        _statusButton.Dispose();
        _ticker.Dispose();
        _shortcuts.Stop();
        _hotkeys.Dispose();
        _tray?.Dispose();
        _tray = null;
        foreach (var window in new Window?[] { _workspace, _settingsWindow, _guide, _answerWindow, _sourceWindow, _picker })
            window?.Close();
    }
}
