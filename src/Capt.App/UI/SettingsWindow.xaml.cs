using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Capt.Core;

namespace Capt.App.UI;

internal partial class SettingsWindow : CaptWindow
{
    private static readonly SystemPrompt NoPrompt = new() { Id = Guid.Empty, Name = "Без системного промпта" };

    private readonly CaptureSession _session;
    private readonly ISettingsStore _settings;
    private bool _updating;

    public SettingsWindow(CaptureSession session, ISettingsStore settings)
    {
        _session = session;
        _settings = settings;
        InitializeComponent();
        DataContext = session;
        ProviderPicker.ItemsSource = Enum.GetValues<ApiProvider>();
        ProviderPicker.SelectedItem = session.Provider;
        HideFullScreenBox.IsChecked = settings.Current.StealthAnswerHideFullScreen;
        CaptureProtectionBox.IsChecked = settings.Current.EnableCaptureProtection;

        session.PropertyChanged += OnSessionChanged;
        IsVisibleChanged += async (_, e) =>
        {
            if ((bool)e.NewValue) await _session.LoadApiKeyIfNeededAsync();
        };
        RefreshKey();
        RefreshPrompts();
    }
    
    private void OnCaptureProtectionChanged(object sender, RoutedEventArgs e)
    {
        var enable = CaptureProtectionBox.IsChecked == true;
        if (enable == _settings.Current.EnableCaptureProtection) return;
        _settings.Update(settings => settings.EnableCaptureProtection = enable);
        Platform.DisplayAffinity.SetGlobalProtection(enable);
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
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
        if (editor.ShowDialog() == true) _session.SaveSystemPrompt(editor.Prompt);
    }

    private void OnDeletePrompt(object sender, RoutedEventArgs e)
    {
        if (_session.ActiveSystemPrompt is not { } prompt) return;
        var answer = MessageBox.Show(this, $"Удалить системный промпт «{prompt.Name}»?", "Capt",
                                     MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.OK) _session.DeleteSystemPrompt(prompt.Id);
    }

    private void OnHideFullScreenChanged(object sender, RoutedEventArgs e)
    {
        var hide = HideFullScreenBox.IsChecked == true;
        _settings.Update(settings => settings.StealthAnswerHideFullScreen = hide);
    }
}
