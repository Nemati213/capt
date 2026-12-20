using System.Windows;
using Capt.App.Audio;
using Capt.App.Platform;
using Capt.App.UI;
using Capt.Core;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Capt.App;

/// <summary>
/// The notification-area icon and its menu, the Windows counterpart of the macOS status item.
/// The menu is refreshed every time it opens, like NSMenuDelegate.menuNeedsUpdate.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ContextMenuStrip _menu = new();
    private readonly Dictionary<CaptAction, Forms.ToolStripMenuItem> _actionItems = [];
    private readonly Forms.ToolStripMenuItem _privacyStatus = new() { Enabled = false };
    private readonly Forms.ToolStripMenuItem _resume = new("Возобновить показ");
    private readonly Forms.ToolStripMenuItem _disableProtection = new("Отключить защиту окон…");
    private readonly Forms.ToolStripMenuItem _guideItem;
    private readonly Forms.ToolStripMenuItem _answerItem;
    private readonly Forms.ToolStripMenuItem _unavailableItem = new() { Enabled = false };
    private readonly Func<MenuState> _state;
    private readonly System.Drawing.Icon _appIcon;
    private System.Drawing.Icon? _statusIcon;
    private StealthStatus? _status;
    private bool _stealth;
    private double _opacity = 1;
    private readonly Forms.ToolStripMenuItem _menuAnswerItem;
    private readonly Forms.ToolStripMenuItem _skipItem = new("Оставить исходную") { Visible = false };
    private readonly Forms.ToolStripMenuItem _recordStatus = new() { Enabled = false };
    private readonly OutputRouter _outputs;
    private readonly Forms.ToolStripMenuItem _liveItem;
    private readonly Forms.ToolStripMenuItem _outputItem = new("Вывод текста");
    private readonly Forms.ToolStripMenuItem _liveTarget = new("Расшифровка");
    private readonly Forms.ToolStripMenuItem _answerTarget = new("Ответ ИИ");
    private readonly Forms.ToolStripMenuItem _showAnswer = new("Показать ответ ИИ");
    private readonly Forms.ToolStripMenuItem _switchAnswer = new();
    private readonly Forms.ToolStripMenuItem _cancelItem;
    private readonly Forms.ToolStripMenuItem _retryItem;
    private readonly Forms.ToolStripMenuItem _keepLocal;
    private readonly Forms.ToolStripMenuItem _cancelWaiting;
    private readonly RecordingAnalysis _analysis;
    private readonly Forms.ToolStripMenuItem _queueNotice = new() { Enabled = false };
    private readonly Forms.ToolStripMenuItem _bufferStatus = new() { Enabled = false };
    private readonly Forms.ToolStripMenuItem _analysisStatus = new() { Enabled = false };
    private readonly RecordingSession _recording;
    private RecordingPhase _phase;
    // Commands outside the main list: enabled state and shortcut follow the same rules as the hotkeys.
    private readonly Dictionary<CaptAction, Forms.ToolStripMenuItem> _commandItems = [];
    private readonly Dictionary<Forms.ToolStripMenuItem, CaptAction> _shortcutItems = [];
    private readonly Forms.ToolStripMenuItem _pickItem = new("Быстрый выбор");

    public TrayIcon(Func<MenuState> state, Action<CaptAction> perform, Action showGuide, Action showAnswer, Action reopen,
                    Action toggleMenuAnswer, RecordingSession recording, OutputRouter outputs, RecordingAnalysis analysis,
                    Action resume, Action disableProtection)
    {
        _state = state;
        _stealth = state().IsStealthEnabled;
        _recording = recording;
        _analysis = analysis;
        _outputs = outputs;
        _liveItem = new Forms.ToolStripMenuItem("", null, (_, _) => outputs.ToggleLive());
        AddDestinations(_liveTarget, true);
        AddDestinations(_answerTarget, false);
        _outputItem.DropDownItems.Add(_liveTarget);
        _outputItem.DropDownItems.Add(_answerTarget);
        _showAnswer.Click += (_, _) => outputs.ShowAnswer();
        _switchAnswer.Click += (_, _) => outputs.ShowAnswer(switchAnswer: true);
        _cancelItem = new Forms.ToolStripMenuItem("Отменить запрос к ИИ", null, (_, _) => analysis.CancelCurrent());
        _retryItem = new Forms.ToolStripMenuItem("", null, async (_, _) => await analysis.RetryAsync());
        _keepLocal = new Forms.ToolStripMenuItem("Отменить отправку после остановки", null,
            (_, _) => recording.KeepThisRecordingLocal());
        _cancelWaiting = new Forms.ToolStripMenuItem("Отменить все ожидающие отправки", null,
            (_, _) => analysis.CancelWaiting());
        _skipItem.Click += async (_, _) =>
        {
            if (recording.Phase == RecordingPhase.Refining) await recording.ExecuteAsync();
        };
        recording.Changed += RefreshRecording;
        _menuAnswerItem = new Forms.ToolStripMenuItem("", null, (_, _) => toggleMenuAnswer());
        _guideItem = new Forms.ToolStripMenuItem("Памятка по сочетаниям…", null, (_, _) => showGuide());
        _shortcutItems[_cancelItem] = CaptAction.CancelRequest;
        _shortcutItems[_retryItem] = CaptAction.RetryRequest;
        _shortcutItems[_liveItem] = CaptAction.ToggleLiveTranscript;
        _shortcutItems[_showAnswer] = CaptAction.ToggleAnswer;
        _shortcutItems[_switchAnswer] = CaptAction.PreviousAnswer;
        foreach (var action in new[] { CaptAction.PickProfile, CaptAction.PickSource, CaptAction.PickInstruction, CaptAction.PickOutput })
            _pickItem.DropDownItems.Add(Command(action, perform));
        _answerItem = new Forms.ToolStripMenuItem("Окно ответа", null, (_, _) => showAnswer());

        _resume.Click += (_, _) => resume();
        _disableProtection.Click += (_, _) => disableProtection();
        _menu.Items.AddRange([_privacyStatus, _resume, _disableProtection]);
        foreach (var action in CaptActions.Menu)
        {
            if (action == CaptAction.ToggleRecording)
            {
                _menu.Items.Add(_recordStatus);
                _menu.Items.Add(_skipItem);
            }
            // Like the macOS menu, the scrolling answer sits right before Stealth Mode.
            if (action == CaptAction.ToggleStealth) _menu.Items.Add(_menuAnswerItem);
            if (action is CaptAction.Settings or CaptAction.ToggleStealth) _menu.Items.Add(new Forms.ToolStripSeparator());
            if (action == CaptAction.Settings) _menu.Items.Add(_guideItem);
            var item = new Forms.ToolStripMenuItem(action.Title(), null, (_, _) => perform(action));
            if (action == CaptAction.Send)
            {
                _menu.Items.Add(_bufferStatus);
                _menu.Items.Add(Command(CaptAction.RemoveLastAttachment, perform));
                _menu.Items.Add(Command(CaptAction.ClearBuffer, perform));
            }
            _actionItems[action] = item;
            _menu.Items.Add(item);
            if (action == CaptAction.ToggleRecording)
            {
                _menu.Items.Add(_keepLocal);
                _menu.Items.Add(_outputItem);
                _menu.Items.Add(_liveItem);
                _menu.Items.Add(_showAnswer);
                _menu.Items.Add(_switchAnswer);
                _menu.Items.Add(Command(CaptAction.CopyAnswer, perform));
                _menu.Items.Add(_pickItem);
            }
            if (action == CaptAction.SendTranscript)
            {
                _menu.Items.Add(_analysisStatus);
                _menu.Items.Add(_queueNotice);
                _menu.Items.Add(_cancelItem);
                _menu.Items.Add(_retryItem);
                _menu.Items.Add(_cancelWaiting);
            }
            if (action == CaptAction.ToggleWindow) _menu.Items.Add(_answerItem);
        }
        _menu.Items.Add(_unavailableItem);
        foreach (var menu in new[] { _menu, _outputItem.DropDown, _liveTarget.DropDown, _answerTarget.DropDown, _pickItem.DropDown })
            menu.Opening += (_, _) =>
            {
                var privacy = WindowPrivacy.Current;
                var error = DisplayAffinity.Apply(menu.Handle, privacy.Enabled);
                if (menu == _menu)
                {
                    _menuProtected = privacy.Enabled && error is null;
                    Refresh();
                    if (privacy.Enabled && !_menuProtected)
                        _privacyStatus.Text = "Меню видно при захвате · подробности скрыты";
                }
            };

        _appIcon = LoadIcon();
        _icon = new Forms.NotifyIcon
        {
            Icon = _appIcon,
            Text = "Capt",
            ContextMenuStrip = _menu,
            Visible = true
        };
        // A left click opens the same menu, like clicking the macOS status item.
        _icon.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) ShowMenu();
        };
        _icon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) reopen();
        };
        // The text colour follows the taskbar theme.
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        WindowPrivacy.Current.Changed += PrivacyChanged;
        RefreshRecording();
    }

    /// <summary>
    /// Shows the Stealth status code in place of the Capt icon, or the icon itself for null.
    /// <paramref name="opacity"/> follows the Capt button (Ctrl+Alt+, and Ctrl+Alt+.).
    /// </summary>
    public void SetStatus(StealthStatus? status, double opacity = 1)
    {
        var stealth = _state().IsStealthEnabled;
        if (status == _status && opacity == _opacity && _stealth == stealth) return;
        _stealth = stealth;
        _status = status;
        _opacity = opacity;
        Redraw();
    }

    private void PrivacyChanged()
    {
        if (_menu.Visible) _menu.Close();
        Redraw();
    }

    private void Redraw()
    {
        // Explorer draws the notification icon outside Capt's protected windows.
        var privacy = WindowPrivacy.Current;
        var status = privacy.Hidden || privacy.Enabled ? null : _status;
        var code = _stealth ? status?.Code() : _recording.StatusCode;
        var previous = _statusIcon;
        _statusIcon = code is null ? null : StatusIconRenderer.Render(code, Forms.SystemInformation.SmallIconSize,
            StatusIconRenderer.IsTaskbarLight(), _stealth ? _opacity : 1);
        _icon.Icon = _statusIcon ?? _appIcon;
        _icon.Text = code is null ? "Capt" : $"Capt — {code}";
        previous?.DestroyHandle();
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (_statusIcon is not null && e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
            Application.Current?.Dispatcher.BeginInvoke(Redraw);
    }

    public void ShowMenu()
    {
        // NotifyIcon only exposes the right-click menu; this private method is the supported workaround.
        typeof(Forms.NotifyIcon)
            .GetMethod("ShowContextMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.Invoke(_icon, null);
    }

    private bool _menuProtected;

    private void RefreshRecording()
    {
        var privateMenu = WindowPrivacy.Current.Hidden || (WindowPrivacy.Current.Enabled && !_menuProtected);
        _recordStatus.Text = privateMenu ? "" : _recording.Status.Replace("&", "&&");
        _recordStatus.Visible = !privateMenu;
        _keepLocal.Visible = _recording.AnalyzeAfterStop;
        var item = _actionItems[CaptAction.ToggleRecording];
        _skipItem.Visible = _recording.Phase == RecordingPhase.Refining;
        item.Visible = _recording.Phase != RecordingPhase.Refining;
        item.Enabled = _recording.CanToggle;
        item.Text = privateMenu ? _recording.CommandTitle : _recording.Source is { } source
            ? $"{_recording.CommandTitle} · {source.Title.Replace("&", "&&")}"
            : "Выбрать источник для записи…";
        if (_phase == _recording.Phase) return;
        _phase = _recording.Phase;
        Redraw();
    }

    private Forms.ToolStripMenuItem Command(CaptAction action, Action<CaptAction> perform)
    {
        var item = new Forms.ToolStripMenuItem(action.Title(), null, (_, _) => perform(action));
        _commandItems[action] = item;
        return item;
    }

    private static void ShowShortcut(Forms.ToolStripMenuItem item, string? shortcut)
    {
        item.ShortcutKeyDisplayString = shortcut ?? "";
        item.ShowShortcutKeys = shortcut is not null;
    }

    private void AddDestinations(Forms.ToolStripMenuItem menu, bool live)
    {
        foreach (var target in Enum.GetValues<TextDestination>())
        {
            if (!live && target == TextDestination.Hidden) continue;
            var title = target switch
            {
                TextDestination.Hidden => "Не показывать",
                TextDestination.Window => "Окно",
                TextDestination.Overlay => "Строка поверх окон",
                _ => "Панель задач"
            };
            var item = new Forms.ToolStripMenuItem(title, null, (_, _) => _outputs.SetDestination(live, target));
            menu.DropDownItems.Add(item);
            menu.DropDownOpening += (_, _) => item.Checked = target == (live
                ? _outputs.Profile.TranscriptOutput : _outputs.Profile.AnswerOutput).Destination;
        }
    }

    private void Refresh()
    {
        RefreshRecording();
        var state = _state();
        var privacy = WindowPrivacy.Current;
        var hidden = privacy.Hidden;
        _privacyStatus.Text = privacy.Failure is not null ? "Защита окон · ошибка Windows"
            : hidden ? "Окна Capt скрыты" : privacy.Enabled ? "Защита окон включена" : "Защита окон отключена";
        _resume.Visible = hidden;
        _disableProtection.Visible = hidden && privacy.Enabled && privacy.Failure is not null;
        _guideItem.Enabled = state.CanShowGuide;
        _answerItem.Enabled = state.CanShowAnswer;
        _outputItem.Visible = !hidden && state.IsStealthEnabled;
        _liveItem.Visible = _outputs.CanShowLive;
        _liveItem.Text = _outputs.Live != TextDestination.Hidden ? "Скрыть расшифровку" : "Показать расшифровку";
        _showAnswer.Visible = !hidden && state.IsStealthEnabled && _outputs.Selected is not null;
        _switchAnswer.Visible = !hidden && state.IsStealthEnabled && _outputs.CanGoBack;
        _switchAnswer.Text = _outputs.OnPrevious ? "К последнему ответу" : "К предыдущему ответу";
        _cancelItem.Visible = state.CanCancelAnalysis;
        _cancelItem.Text = state.IsStreaming ? "Остановить ответ ИИ" : "Отменить запрос к ИИ";
        _retryItem.Visible = !hidden && state.RetryLabel is not null;
        _retryItem.Text = state.RetryLabel ?? "";
        _cancelWaiting.Visible = _analysis.WaitingCount > 0;
        _analysisStatus.Visible = state.AnalysisProgress is not null || _analysis.WaitingCount > 0;
        _analysisStatus.Text = _analysis.WaitingCount == 0 ? state.AnalysisProgress ?? ""
            : $"{state.AnalysisProgress} · В очереди: {_analysis.WaitingCount}";
        _queueNotice.Visible = state.QueueNotice is not null;
        _queueNotice.Text = state.QueueNotice is null ? "" : "Проблема при обработке очереди";
        _queueNotice.ToolTipText = privacy.Enabled || hidden ? "" : state.QueueNotice ?? "";
        _bufferStatus.Text = state.BufferLabel;
        foreach (var (action, item) in _actionItems)
        {
            item.Enabled = state.IsEnabled(action);
            var shortcut = state.ShortcutFor(action);
            item.ShortcutKeyDisplayString = shortcut ?? "";
            item.ShowShortcutKeys = shortcut is not null;
            if (action == CaptAction.ToggleWindow)
                item.Text = state.IsWorkspaceFocused ? "Скрыть окно Capt" : action.Title();
            else if (action == CaptAction.ToggleStealth)
                item.Checked = state.IsStealthEnabled;
        }
        foreach (var (action, item) in _commandItems)
        {
            item.Enabled = state.IsEnabled(action);
            ShowShortcut(item, state.ShortcutFor(action));
        }
        _commandItems[CaptAction.CopyAnswer].Visible = !hidden;
        _pickItem.Visible = !hidden;
        foreach (var (item, action) in _shortcutItems) ShowShortcut(item, state.ShortcutFor(action));
        _menuAnswerItem.Visible = !hidden && state.IsStealthEnabled;
        _menuAnswerItem.Enabled = state.CanScrollAnswer;
        _menuAnswerItem.Text = state.IsAnswerScrolling ? "Остановить бегущую строку" : "Показать ответ в кнопке Capt";
        _menuAnswerItem.ShortcutKeyDisplayString = state.MenuAnswerShortcut ?? "";
        _menuAnswerItem.ShowShortcutKeys = state.MenuAnswerShortcut is not null;
        _unavailableItem.Visible = state.Unavailable.Count > 0;
        _unavailableItem.Text = $"Недоступны сочетания: {string.Join(", ", state.Unavailable)}";
    }

    private static System.Drawing.Icon LoadIcon()
    {
        var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Capt;component/Assets/Capt.ico"));
        using var stream = resource!.Stream;
        return new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
    }

    public void Dispose()
    {
        _recording.Changed -= RefreshRecording;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        WindowPrivacy.Current.Changed -= PrivacyChanged;
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _statusIcon?.DestroyHandle();
        _statusIcon = null;
        _appIcon.Dispose();
    }
}

/// <summary>Draws a short status code as a tray icon, the counterpart of the macOS status item title.</summary>
internal static class StatusIconRenderer
{
    public static System.Drawing.Icon Render(string code, System.Drawing.Size size, bool lightTaskbar, double opacity = 1)
    {
        var alpha = (int)Math.Round(255 * Math.Clamp(opacity, 0, 1));
        using var bitmap = new System.Drawing.Bitmap(size.Width, size.Height,
                                                     System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        {
            graphics.Clear(System.Drawing.Color.Transparent);
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var format = new System.Drawing.StringFormat(System.Drawing.StringFormat.GenericTypographic)
            {
                Alignment = System.Drawing.StringAlignment.Center,
                LineAlignment = System.Drawing.StringAlignment.Center,
                FormatFlags = System.Drawing.StringFormatFlags.NoWrap
            };
            using var font = FitFont(graphics, code, size, format);
            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(
                alpha, lightTaskbar ? System.Drawing.Color.Black : System.Drawing.Color.White));
            graphics.DrawString(code, font, brush, new System.Drawing.RectangleF(0, 0, size.Width, size.Height), format);
        }
        var handle = bitmap.GetHicon();
        // Icon.FromHandle does not own the handle; TrayIcon destroys it when the icon is replaced.
        return System.Drawing.Icon.FromHandle(handle);
    }

    // A condensed face keeps three letters readable in a 16 px icon. Bahnschrift ships with Windows 10 and later.
    private static readonly string[] FontCandidates = ["Bahnschrift SemiBold Condensed", "Bahnschrift", "Segoe UI"];
    private static readonly Lazy<System.Drawing.FontFamily> Family = new(() =>
    {
        foreach (var name in FontCandidates)
        {
            try
            {
                return new System.Drawing.FontFamily(name);
            }
            catch (ArgumentException)
            {
                // Not installed; try the next one.
            }
        }
        return System.Drawing.FontFamily.GenericSansSerif;
    });

    /// <summary>The largest bold font, in pixels, that fits the code into the icon with a margin on both sides.</summary>
    private static System.Drawing.Font FitFont(System.Drawing.Graphics graphics, string code, System.Drawing.Size size,
                                               System.Drawing.StringFormat format)
    {
        var width = size.Width - Math.Max(2, size.Width / 8);
        // Two-letter codes stay the same height as three-letter ones.
        for (var pixels = size.Height * 3 / 4; ; pixels--)
        {
            var style = Family.Value.IsStyleAvailable(System.Drawing.FontStyle.Bold)
                ? System.Drawing.FontStyle.Bold : System.Drawing.FontStyle.Regular;
            var font = new System.Drawing.Font(Family.Value, pixels, style, System.Drawing.GraphicsUnit.Pixel);
            var measured = graphics.MeasureString(code, font, int.MaxValue, format);
            if (pixels <= 6 || measured.Width <= width) return font;
            font.Dispose();
        }
    }

    /// <summary>Whether the taskbar uses the light theme (Windows 10 1903 and later).</summary>
    public static bool IsTaskbarLight()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("SystemUsesLightTheme") is int value && value != 0;
    }
}

internal static class IconHandles
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    /// <summary>Releases an icon created by <see cref="System.Drawing.Icon.FromHandle"/>.</summary>
    public static void DestroyHandle(this System.Drawing.Icon icon)
    {
        var handle = icon.Handle;
        icon.Dispose();
        DestroyIcon(handle);
    }
}

/// <summary>What the tray menu shows when it opens.</summary>
internal sealed record MenuState(
    Func<CaptAction, bool> IsEnabled,
    Func<CaptAction, string?> ShortcutFor,
    IReadOnlyList<string> Unavailable,
    bool IsWorkspaceFocused,
    bool IsStealthEnabled,
    bool CanShowGuide,
    bool CanShowAnswer,
    bool CanCancelAnalysis,
    string? RetryLabel,
    string? AnalysisProgress,
    string? QueueNotice,
    string BufferLabel,
    bool CanScrollAnswer = false,
    bool IsAnswerScrolling = false,
    string? MenuAnswerShortcut = null,
    bool IsStreaming = false);
