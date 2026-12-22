using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Capt.App.Audio;
using Capt.Core;

namespace Capt.App.UI;

internal partial class SettingsWindow : CaptWindow
{
    internal static readonly SystemPrompt NoPrompt = new() { Id = Guid.Empty, Name = "Без системного промпта" };

    private readonly CaptureSession _session;
    private readonly ISettingsStore _settings;
    private bool _updating;

    public SettingsWindow(CaptureSession session, ISettingsStore settings, RecordingSession recording, GlobalShortcuts shortcuts)
    {
        _session = session;
        _settings = settings;
        _recording = recording;
        _shortcuts = shortcuts;
        InitializeComponent();
        SelectSavedTheme();
        DataContext = session;
        ProviderPicker.ItemsSource = Enum.GetValues<ApiProvider>();
        ProviderPicker.SelectedItem = session.Provider;
        AnswerLengthPicker.ItemsSource = Enum.GetValues<AnswerLength>()
            .OrderBy(length => length.MaxTokens())
            .ToDictionary(length => length, length => $"{length.Title()} · до {length.MaxTokens()} токенов");
        InitializeProfiles();
        Hotkeys.Attach(settings, shortcuts);
        Hotkeys.Saved += RefreshShortcuts;
        RefreshShortcuts();
        CaptureProtectionBox.IsChecked = settings.Current.EnableCaptureProtection;

        session.PropertyChanged += OnSessionChanged;
        IsVisibleChanged += async (_, e) =>
        {
            if (!(bool)e.NewValue)
            {
                StopCheck();
                Hotkeys.Discard();
                return;
            }
            CaptureProtectionBox.IsChecked = settings.Current.EnableCaptureProtection;
            await _session.LoadApiKeyIfNeededAsync();
        };
        RefreshKey();
        RefreshPrompts();
    }
    
    internal event Action? ThemeChanged;

    private void SelectSavedTheme()
    {
        var option = _settings.Current.Theme switch
        {
            AppTheme.Dark => DarkTheme,
            AppTheme.Light => LightTheme,
            _ => SystemTheme
        };
        option.IsChecked = true;
    }

    private void OnThemeChecked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: AppTheme theme } || theme == _settings.Current.Theme) return;
        if (!_settings.TrySaveTheme(theme))
        {
            ThemeError.Visibility = Visibility.Visible;
            SelectSavedTheme();
            return;
        }
        ThemeError.Visibility = Visibility.Collapsed;
        ThemeChanged?.Invoke();
    }

    private void RefreshShortcuts()
    {
        StopCheck();
        PrivacyHint.Text = $"{_settings.Current.Shortcuts.Label(CaptAction.HideContent)} скрывает окна до возобновления показа в трее. " +
            "Защита Windows работает не со всеми способами захвата.";
        _session.RefreshShortcutHints();
    }

    private void OnCaptureProtectionChanged(object sender, RoutedEventArgs e)
    {
        var enable = CaptureProtectionBox.IsChecked == true;
        if (enable == _settings.Current.EnableCaptureProtection) return;
        _settings.Update(settings => settings.EnableCaptureProtection = enable);
        Platform.WindowPrivacy.Current.SetProtection(enable);
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CaptureSession.Provider) or nameof(CaptureSession.Model)
            or nameof(CaptureSession.DraftApiKey) or nameof(CaptureSession.IsUpdatingKey)) StopCheck();
        switch (e.PropertyName)
        {
            case nameof(CaptureSession.SystemPrompts) or nameof(CaptureSession.ActiveSystemPrompt):
                RefreshPrompts();
                break;
            default:
                RefreshKey();
                break;
        }
    }

    private void RefreshKey()
    {
        if (KeyBox.Password != _session.DraftApiKey)
        {
            _updating = true;
            KeyBox.Password = _session.DraftApiKey;
            _updating = false;
        }
        KeyPlaceholder.Visibility = KeyBox.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SaveKeyButton.Content = _session.TrimmedDraftKey.Length == 0 && _session.HasKey
            ? "Удалить ключ"
            : "Сохранить ключ";
        KeyHint.Text = _session.HasKey
            ? "Ключ сохранён в диспетчере учётных данных Windows. Чтобы удалить его, очистите поле."
            : "Сохранённый ключ будет доступен после перезапуска Capt.";
    }

    private void RefreshPrompts()
    {
        _updating = true;
        var items = new List<SystemPrompt> { NoPrompt };
        items.AddRange(_session.SystemPrompts);
        PromptPicker.ItemsSource = items;
        PromptPicker.SelectedItem = _session.ActiveSystemPrompt is { } active
            ? items.First(prompt => prompt.Id == active.Id)
            : NoPrompt;
        _updating = false;

        var hasActive = _session.ActiveSystemPrompt is not null;
        EditPromptButton.Visibility = hasActive ? Visibility.Visible : Visibility.Collapsed;
        DeletePromptButton.Visibility = EditPromptButton.Visibility;
    }

    private void OnKeyChanged(object sender, RoutedEventArgs e)
    {
        KeyPlaceholder.Visibility = KeyBox.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!_updating) _session.DraftApiKey = KeyBox.Password;
    }

    private async void OnSaveKey(object sender, RoutedEventArgs e) => await _session.SaveApiKeyAsync();

    private async void OnProviderSelected(object sender, SelectionChangedEventArgs e)
    {
        if (ProviderPicker.SelectedItem is ApiProvider provider)
            await _session.SelectProviderAsync(provider);
        ProviderPicker.SelectedItem = _session.Provider;
    }

    private void OnPromptSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || PromptPicker.SelectedItem is not SystemPrompt prompt) return;
        _session.SelectSystemPrompt(prompt.Id == Guid.Empty ? null : prompt.Id);
    }

    private void OnAddPrompt(object sender, RoutedEventArgs e) => EditPrompt(new SystemPrompt());

    private void OnEditPrompt(object sender, RoutedEventArgs e)
    {
        if (_session.ActiveSystemPrompt is { } prompt) EditPrompt(prompt.Copy());
    }

    private void EditPrompt(SystemPrompt prompt)
    {
        var editor = new PromptEditorWindow(prompt) { Owner = this };
        if (Platform.WindowPrivacy.Current.ShowDialog(editor)) _session.SaveSystemPrompt(editor.Prompt);
    }

    private void OnDeletePrompt(object sender, RoutedEventArgs e)
    {
        if (_session.ActiveSystemPrompt is not { } prompt) return;
        if (PrivateDialog.Confirm(this, "Capt", $"Удалить системный промпт «{prompt.Name}»?", "Удалить"))
            _session.DeleteSystemPrompt(prompt.Id);
    }
}
