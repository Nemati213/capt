using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.UI;

internal partial class HotkeyEditor : UserControl
{
    internal sealed record Row(ShortcutCommand Command, Hotkey? Key, string? Header, string? Warning)
    {
        public string Label => Key?.ToString() ?? "Не назначено";
        public string EditName => $"{Command.Title}, {Label}";
        public string ResetName => $"Вернуть {Command.Default} для «{Command.Title}»";
        public string ClearName => $"Снять назначение «{Command.Title}»";
        public bool Changed => Key != Command.Default;
        public bool Removable => Key != null && Command.Action != CaptAction.HideContent;
        public Visibility HeaderVisibility => Header == null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility WarningVisibility => Warning == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private ISettingsStore _settings = null!;
    private GlobalShortcuts _shortcuts = null!;
    private ShortcutMap _draft = new();
    private ShortcutCommand? _editing;
    private Hotkey? _candidate;
    private ShortcutCommand? _replace;
    private bool _updating;
    private readonly HashSet<Hotkey> _busy = [];
    public event Action? Saved;

    public HotkeyEditor()
    {
        InitializeComponent();
        KeyBox.ItemsSource = Enum.GetValues<ShortcutKey>().Select(k => new Hotkey(k)).ToList();
    }

    internal void Attach(ISettingsStore settings, GlobalShortcuts shortcuts)
    {
        _settings = settings;
        _shortcuts = shortcuts;
        _draft = settings.Current.Shortcuts.Copy();
        _updating = true;
        FeedbackPicker.ItemsSource = new Dictionary<CommandFeedback, string>
        {
            [CommandFeedback.Notification] = "Короткое уведомление",
            [CommandFeedback.Taskbar] = "Строка на кнопке Capt в Stealth Mode",
            [CommandFeedback.ErrorsOnly] = "Только ошибки и недоступные команды",
            [CommandFeedback.Off] = "Не показывать"
        };
        FeedbackPicker.SelectedValue = settings.Current.CommandFeedback;
        _updating = false;
        _shortcuts.Editing = key =>
        {
            if (_editing == null || !IsVisible || Window.GetWindow(this)?.IsActive != true) return false;
            SetCandidate(key);
            return true;
        };
        IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue) RefreshAvailability();
            else EndEdit();
        };
    }

    private void OnFeedbackChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || _settings is null || FeedbackPicker.SelectedValue is not CommandFeedback mode) return;
        _settings.Update(settings => settings.CommandFeedback = mode);
    }

    internal void Discard()
    {
        _draft = _settings.Current.Shortcuts.Copy();
        EndEdit();
        Render();
    }

    private void RefreshAvailability()
    {
        _busy.Clear();
        foreach (var command in ShortcutCommand.All)
            if (_draft.Active(command) is { } key && !_shortcuts.CanRegister(key)) _busy.Add(key);
        Render();
    }

    private void Render(string? message = null, bool error = false)
    {
        EnabledBox.IsChecked = _draft.Enabled;
        var filter = Search.Text.Trim().Replace(" ", "");
        var rows = new List<Row>();
        string? group = null;
        foreach (var command in ShortcutCommand.All)
        {
            var key = _draft[command];
            if (Unassigned.IsChecked == true && key != null) continue;
            if (!$"{command.Group} {command.Title} {key}".Replace(" ", "").Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            var warning = _draft.Problem(command);
            if (warning == null && _draft.Active(command) is { } assigned && _busy.Contains(assigned))
                warning = "Занято или недоступно в Windows";
            rows.Add(new(command, key, group == command.Group ? null : command.Group, warning));
            group = command.Group;
        }
        Rows.ItemsSource = rows;
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var current = _settings.Current.Shortcuts;
        var dirty = current.Enabled != _draft.Enabled || ShortcutCommand.All.Any(c => current[c] != _draft[c]);
        SaveButton.IsEnabled = dirty;
        Status.Foreground = (Brush)FindResource(error ? "ErrorBrush" : "SecondaryTextBrush");
        Status.Text = message ?? (dirty ? "Изменения вступят в силу после сохранения." :
            "Нажмите на сочетание, чтобы изменить его. Кнопка ↺ вернёт исходное значение.");
    }

    private void OnFilter(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        Render();
        Scroller.ScrollToTop();
    }

    private void OnEnabled(object sender, RoutedEventArgs e)
    {
        _draft.Enabled = EnabledBox.IsChecked == true;
        RefreshAvailability();
    }

    private void OnResetAll(object sender, RoutedEventArgs e)
    {
        _draft = new();
        RefreshAvailability();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Discard();

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (_shortcuts.TryApply(_draft, _settings) is { } error)
        {
            RefreshAvailability();
            Render(error, error: true);
            return;
        }
        Saved?.Invoke();
        Render("Сочетания сохранены.");
    }

    private static ShortcutCommand Target(object sender) => ((Row)((Button)sender).DataContext).Command;

    private void OnClear(object sender, RoutedEventArgs e)
    {
        var command = Target(sender);
        if (command.Action == CaptAction.HideContent) return;
        _draft[command] = null;
        Render();
    }

    private void OnReset(object sender, RoutedEventArgs e)
    {
        var command = Target(sender);
        _draft[command] = command.Default;
        RefreshAvailability();
    }

    private void OnEdit(object sender, RoutedEventArgs e) => BeginEdit(Target(sender));

    internal void BeginEdit(ShortcutCommand command)
    {
        _editing = command;
        GroupTitle.Text = command.Group;
        CommandTitle.Text = command.Title;
        Original.Text = $"Сейчас — {_draft[command]?.ToString() ?? "не назначено"}. По умолчанию — {command.Default}.";
        ListPane.Visibility = Visibility.Collapsed;
        EditPane.Visibility = Visibility.Visible;
        SetCandidate(_draft[command] ?? command.Default);
        CaptureBox.Focus();
    }

    private void EndEdit()
    {
        _editing = null;
        EditPane.Visibility = Visibility.Collapsed;
        ListPane.Visibility = Visibility.Visible;
    }

    private void OnBack(object sender, RoutedEventArgs e) => EndEdit();

    private void OnEditorKey(object sender, KeyEventArgs e)
    {
        if (_editing == null) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape && !KeyBox.IsDropDownOpen)
        {
            e.Handled = true;
            EndEdit();
            return;
        }
        if (!CaptureBox.IsKeyboardFocused || key == Key.Tab) return;
        e.Handled = true;
        if (e.IsRepeat || key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift)
            return;
        SetCandidate(new((ShortcutKey)KeyInterop.VirtualKeyFromKey(key), (HotkeyModifiers)Keyboard.Modifiers));
    }

    private void OnManual(object sender, RoutedEventArgs e)
    {
        if (_updating || _editing == null || KeyBox.SelectedItem is not Hotkey key) return;
        var modifiers = HotkeyModifiers.None;
        if (CtrlBox.IsChecked == true) modifiers |= HotkeyModifiers.Ctrl;
        if (AltBox.IsChecked == true) modifiers |= HotkeyModifiers.Alt;
        if (ShiftBox.IsChecked == true) modifiers |= HotkeyModifiers.Shift;
        SetCandidate(new(key.Key, modifiers));
    }

    internal void SetCandidate(Hotkey key)
    {
        if (_editing == null) return;
        _updating = true;
        CtrlBox.IsChecked = key.Modifiers.HasFlag(HotkeyModifiers.Ctrl);
        AltBox.IsChecked = key.Modifiers.HasFlag(HotkeyModifiers.Alt);
        ShiftBox.IsChecked = key.Modifiers.HasFlag(HotkeyModifiers.Shift);
        KeyBox.SelectedItem = new Hotkey(key.Key);
        _updating = false;
        CaptureBox.Text = Enum.IsDefined(key.Key) ? key.ToString() : "Выберите другую клавишу";
        var check = _draft.Copy();
        check[_editing] = key;
        var problem = check.Problem(_editing, out var duplicate);
        _replace = null;
        if (duplicate != null && duplicate.Action != CaptAction.HideContent)
        {
            check[duplicate] = null;
            if (check.Problem(_editing) == null)
            {
                _replace = duplicate;
                problem += " При переназначении эта команда останется без сочетания.";
            }
        }
        if ((problem == null || _replace != null) && !_shortcuts.CanRegister(key))
        {
            _replace = null;
            problem = Win32Hotkeys.TypesCharacter(key)
                ? "В одной из раскладок это сочетание вводит символ через AltGr."
                : "Сочетание занято другим приложением или зарезервировано Windows.";
        }
        _candidate = problem == null || _replace != null ? key : null;
        ApplyButton.IsEnabled = problem == null;
        ReassignButton.Visibility = _replace == null ? Visibility.Collapsed : Visibility.Visible;
        Feedback.Foreground = (Brush)FindResource(problem == null ? "SecondaryTextBrush" : "ErrorBrush");
        Feedback.Text = problem ?? "Сочетание доступно. После применения сохраните изменения в списке.";
    }

    private void OnReassign(object sender, RoutedEventArgs e)
    {
        if (_editing == null || _replace == null || _candidate == null) return;
        _draft[_replace] = null;
        _replace = null;
        OnApply(sender, e);
    }

    private void OnApply(object sender, RoutedEventArgs e)
    {
        if (_editing == null || _replace != null || _candidate is not { } key) return;
        _draft[_editing] = key;
        _busy.Remove(key);
        EndEdit();
        Render();
    }
}
