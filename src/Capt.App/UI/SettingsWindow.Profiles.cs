using System.Windows;
using System.Windows.Controls;
using Capt.App.Audio;
using Capt.Core;

namespace Capt.App.UI;

internal partial class SettingsWindow
{
    private readonly RecordingSession _recording;
    private bool _readingProfile;
    public event Action? EnterStealth;

    private void InitializeProfiles()
    {
        Picker.Attach(_recording);
        _recording.Changed += RefreshRecording;
        Closed += (_, _) => _recording.Changed -= RefreshRecording;
        ReviewBox.IsChecked = _settings.Current.ReviewProfileOnEntry;
        TextProvider.ItemsSource = Enum.GetValues<ApiProvider>();
        TextTemplate.ItemsSource = _session.TranscriptTemplates;
        ScreenshotLimitPicker.ItemsSource = Enumerable.Range(1, StealthProfile.MaxScreenshotLimit);
        var targets = new Dictionary<TextDestination, string>
        {
            [TextDestination.Hidden] = "Не показывать",
            [TextDestination.Window] = "Окно",
            [TextDestination.Overlay] = "Строка поверх окон",
            [TextDestination.Taskbar] = "Панель задач"
        };
        LiveTarget.ItemsSource = targets;
        AnswerTarget.ItemsSource = targets.Where(t => t.Key != TextDestination.Hidden).ToArray();
        IsVisibleChanged += (_, _) => { if (IsVisible) RefreshProfile(); };
        RefreshRecording();
        RefreshProfile();
    }

    private void RefreshRecording()
    {
        ProfileEditor.IsEnabled = _recording.CanConfigure;
        ClearSource.Visibility = _settings.Current.ActiveProfile.ProcessName is null ? Visibility.Collapsed : Visibility.Visible;
        SourceStatus.Text = _recording.Status;
    }

    private void OnClearSource(object sender, RoutedEventArgs e) => _recording.Configure(null, _recording.Language);

    /// <summary>The active profile changed outside this window, for example from the quick list.</summary>
    internal void ProfileChangedElsewhere()
    {
        RefreshRecording();
        RefreshProfile();
    }

    private void RefreshProfile()
    {
        _readingProfile = true;
        try
        {
            var settings = _settings.Current;
            var profile = settings.ActiveProfile;
            Profiles.ItemsSource = settings.Profiles.ToArray();
            Profiles.SelectedItem = profile;
            DeleteProfile.IsEnabled = settings.Profiles.Count > 1;
            NewName.Clear();
            AutoScreenshotsBox.IsChecked = profile.AutoSendScreenshots;
            ScreenshotLimitPicker.SelectedItem = profile.ScreenshotLimit;
            AnalyzeBox.IsChecked = profile.AfterStop == AfterStopAction.SaveAndAnalyze;
            TextProvider.SelectedItem = profile.TranscriptProvider ?? _session.Provider;
            TextTemplate.SelectedValue = profile.TemplateId ?? _session.SelectedTemplate.Id;
            LiveTarget.SelectedValue = profile.TranscriptOutput.Destination;
            AnswerTarget.SelectedValue = profile.AnswerOutput.Destination;
            HideFullScreenBox.IsChecked = profile.AnswerOutput.HideFullScreen;
            LoadStyles(profile);
        }
        finally { _readingProfile = false; }
    }

    private void ChangeProfile(Action<AppSettings> change)
    {
        if (!_recording.CanConfigure) return;
        _settings.Update(change);
        _session.RefreshBufferProfile();
        _recording.LoadProfile();
        RefreshProfile();
    }

    private void OnProfileSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_readingProfile && Profiles.SelectedItem is StealthProfile profile)
            ChangeProfile(settings => settings.ActiveProfileId = profile.Id);
    }

    private void OnNameChanged(object sender, TextChangedEventArgs e)
    {
        var name = NewName.Text.Trim();
        AddProfile.IsEnabled = name.Length > 0 && !_settings.Current.Profiles.Any(p =>
            string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private void OnAddProfile(object sender, RoutedEventArgs e) =>
        ChangeProfile(settings => settings.AddProfile(NewName.Text));

    private void OnDeleteProfile(object sender, RoutedEventArgs e)
    {
        var current = _settings.Current.ActiveProfile;
        if (_settings.Current.Profiles.Count <= 1 ||
            !PrivateDialog.Confirm(this, "Capt", $"Удалить профиль «{current.Name}»? Записи сохранятся.", "Удалить")) return;
        ChangeProfile(settings =>
        {
            settings.Profiles.Remove(current);
            settings.ActiveProfileId = settings.Profiles[0].Id;
        });
    }

    private void OnScreenshotOptionsChanged(object sender, RoutedEventArgs e)
    {
        if (_readingProfile || !_recording.CanConfigure || ScreenshotLimitPicker.SelectedItem is not int limit) return;
        _settings.Update(settings =>
        {
            settings.ActiveProfile.AutoSendScreenshots = AutoScreenshotsBox.IsChecked == true;
            settings.ActiveProfile.ScreenshotLimit = limit;
        });
        _session.RefreshBufferProfile();
    }

    private void OnProfileChanged(object sender, RoutedEventArgs e)
    {
        if (_readingProfile || !_recording.CanConfigure || TextProvider.SelectedItem is not ApiProvider provider ||
            TextTemplate.SelectedValue is not string templateId) return;
        _settings.Update(settings =>
        {
            var profile = settings.ActiveProfile;
            profile.AfterStop = AnalyzeBox.IsChecked == true ? AfterStopAction.SaveAndAnalyze : AfterStopAction.SaveOnly;
            profile.TranscriptProvider = provider;
            profile.TemplateId = templateId;
        });
    }

    private void LoadStyles(StealthProfile profile)
    {
        LiveStyle.LoadOutput(_settings, profile.TranscriptOutput, "Речь · Начинаем");
        AnswerStyle.LoadOutput(_settings, profile.AnswerOutput, "ИИ · Ответ готов");
    }

    private void OnOutputChanged(object sender, RoutedEventArgs e)
    {
        if (_readingProfile || LiveTarget.SelectedValue is not TextDestination live ||
            AnswerTarget.SelectedValue is not TextDestination answer) return;
        _settings.Update(settings =>
        {
            var profile = settings.ActiveProfile;
            profile.TranscriptOutput.Destination = live;
            profile.AnswerOutput.Destination = answer;
            profile.AnswerOutput.HideFullScreen = HideFullScreenBox.IsChecked == true;
        });
        LoadStyles(_settings.Current.ActiveProfile);
    }

    private void OnReviewChanged(object sender, RoutedEventArgs e) =>
        _settings.Update(settings => settings.ReviewProfileOnEntry = ReviewBox.IsChecked == true);

    private void OnEnter(object sender, RoutedEventArgs e) => EnterStealth?.Invoke();
}
