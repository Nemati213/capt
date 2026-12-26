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
        RecentPicker.ItemsSource = StealthProfile.RecentChoices.ToDictionary(s => s,
            s => s < 60 ? $"{s} секунд" : $"{s / 60} {(s == 300 ? "минут" : "минуты")}");
        MemoryPicker.ItemsSource = StealthProfile.MemoryChoices.ToDictionary(n => n,
            n => n switch { 0 => "Выключена", 3 => "3 вопроса", _ => $"{n} вопросов" });
        LiveTarget.ItemsSource = OutputRouter.Targets(true).ToDictionary(d => d, AppController.DestinationTitle);
        AnswerTarget.ItemsSource = OutputRouter.Targets(false).ToDictionary(d => d, AppController.DestinationTitle);
        AnswerMode.ItemsSource = new Dictionary<AnswerVisibility, string>
        {
            [AnswerVisibility.Manual] = "Только по команде",
            [AnswerVisibility.Timed] = "После готовности на время",
            [AnswerVisibility.Streaming] = "С начала генерации до скрытия",
            [AnswerVisibility.UntilHidden] = "После готовности до скрытия"
        };
        CursorLines.ItemsSource = Enumerable.Range(1, 8);
        QuestionLines.ItemsSource = Enumerable.Range(1, 8);
        QuestionSize.ItemsSource = Enumerable.Range(10, 19);
        QuestionOpacity.ItemsSource = Enumerable.Range(QuestionSettings.MinOpacity, 11 - QuestionSettings.MinOpacity)
            .Select(step => KeyValuePair.Create(step, $"{step * 10} %")).Prepend(KeyValuePair.Create(0, "Как у ответа")).ToArray();
        CursorSeconds.ItemsSource = Enumerable.Range(1, 15);
        AnswerDuration.ItemsSource = Enumerable.Range(1, 120);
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
            AutoSelectionBox.IsChecked = profile.AutoSendSelection;
            ScreenshotLimitPicker.SelectedItem = profile.ScreenshotLimit;
            RecentPicker.SelectedValue = profile.RecentSeconds;
            MemoryPicker.SelectedValue = profile.MemoryTurns;
            AnalyzeBox.IsChecked = profile.AfterStop == AfterStopAction.SaveAndAnalyze;
            TextProvider.SelectedItem = profile.TranscriptProvider ?? _session.Provider;
            TextTemplate.SelectedValue = profile.TemplateId ?? _session.SelectedTemplate.Id;
            LiveTarget.SelectedValue = profile.TranscriptOutput.Destination;
            AnswerTarget.SelectedValue = profile.AnswerOutput.Destination;
            AnswerMode.SelectedValue = profile.ShowAnswers;
            AnswerDuration.SelectedItem = profile.AnswerSeconds;
            AnswerDuration.IsEnabled = profile.ShowAnswers == AnswerVisibility.Timed;
            CopyAnswers.IsChecked = profile.CopyAnswers;
            RefreshFollowUps();
            CursorEditor.LoadProfile(_settings);
            HideFullScreenBox.IsChecked = profile.AnswerOutput.HideFullScreen;
            LoadQuestionLayout(profile.Question);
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
        var duplicate = name.Length > 0 && _settings.Current.Profiles.Any(p =>
            string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        AddProfile.IsEnabled = name.Length > 0 && !duplicate;
        DuplicateName.Visibility = duplicate ? Visibility.Visible : Visibility.Collapsed;
        FieldError.Set(NewName, duplicate ? DuplicateName.Text : null);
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

    private void OnSendOptionsChanged(object sender, RoutedEventArgs e)
    {
        if (_readingProfile || !_recording.CanConfigure || ScreenshotLimitPicker.SelectedItem is not int limit ||
            RecentPicker.SelectedValue is not int recent || MemoryPicker.SelectedValue is not int memory) return;
        _settings.Update(settings =>
        {
            settings.ActiveProfile.AutoSendScreenshots = AutoScreenshotsBox.IsChecked == true;
            settings.ActiveProfile.AutoSendSelection = AutoSelectionBox.IsChecked == true;
            settings.ActiveProfile.ScreenshotLimit = limit;
            settings.ActiveProfile.RecentSeconds = recent;
            settings.ActiveProfile.MemoryTurns = memory;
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

    private static readonly int[] TextWidths = [180, 220, 260, 300, 316, 340, 380, 420, 480, 540, 600, 640];

    // Preserve nonstandard values from a saved profile.
    private static void SetChoices(ComboBox picker, IEnumerable<int> values, int current)
    {
        picker.ItemsSource = values.Append(current).Distinct().Order();
        picker.SelectedItem = current;
    }

    private void LoadQuestionLayout(QuestionSettings layout)
    {
        static void SetShift(ComboBox picker, int limit, int current, string before, string after)
        {
            int[] steps = [4, 8, 10, 12, 16, 20, 28, 36, 48, 64, 80, 100, 130, 160, 200, 240, 300, 360, 400, 480, 560, 640];
            var shifts = steps.Where(step => step <= limit);
            picker.ItemsSource = shifts.Select(step => -step).Append(0).Concat(shifts).Append(current).Distinct().Order()
                .ToDictionary(shift => shift, shift => shift == 0 ? "Без сдвига" : $"{Math.Abs(shift)} {(shift < 0 ? before : after)}");
            picker.SelectedValue = current;
        }
        QuestionTextBox.IsChecked = layout.ShowText;
        QuestionOpacity.SelectedValue = layout.Opacity ?? 0;
        SetChoices(QuestionWidth, TextWidths, layout.Width);
        QuestionLines.SelectedItem = layout.Lines;
        QuestionSize.SelectedItem = layout.FontSize;
        SetShift(QuestionX, QuestionSettings.MaxOffsetX, layout.OffsetX, "влево", "вправо");
        SetShift(QuestionY, QuestionSettings.MaxOffsetY, layout.OffsetY, "выше", "ниже");
    }

    private void OnQuestionLayoutChanged(object sender, RoutedEventArgs e)
    {
        if (_readingProfile || QuestionWidth.SelectedItem is not int width || QuestionLines.SelectedItem is not int lines ||
            QuestionSize.SelectedItem is not int size || QuestionX.SelectedValue is not int x || QuestionY.SelectedValue is not int y ||
            QuestionOpacity.SelectedValue is not int opacity) return;
        _settings.Update(s => s.ActiveProfile.Question = new()
        {
            ShowText = QuestionTextBox.IsChecked == true, Opacity = opacity == 0 ? null : opacity,
            Width = width, Lines = lines, FontSize = size, OffsetX = x, OffsetY = y
        });
    }

    private void LoadStyles(StealthProfile profile)
    {
        LiveStyle.LoadOutput(_settings, profile.TranscriptOutput, "Речь · Начинаем");
        var output = profile.AnswerOutput;
        var cursor = output.Destination == TextDestination.CursorCard;
        AnswerStyle.LoadOutput(_settings, output, cursor ? "Ответ 42" : "ИИ · Ответ готов");
        CursorTextOptions.Visibility = cursor ? Visibility.Visible : Visibility.Collapsed;
        if (!cursor) return;

        _loadingCursorLayout = true;
        try
        {
            SetChoices(CursorWidth, TextWidths, output.CursorWidth);
            CursorLines.SelectedItem = output.CursorLines;
            CursorSeconds.SelectedItem = output.CursorPageSeconds;
            var offsets = Enumerable.Range(0, 31).Select(i => i * 4);
            SetChoices(CursorX, offsets, output.CursorOffsetX);
            SetChoices(CursorY, offsets, output.CursorOffsetY);
        }
        finally { _loadingCursorLayout = false; }
    }

    private bool _loadingCursorLayout;

    private void OnCursorLayoutChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingCursorLayout || _readingProfile || sender is not ComboBox { SelectedItem: int value }) return;
        _settings.Update(s =>
        {
            var output = s.AnswerOutput;
            if (sender == CursorWidth) output.CursorWidth = value;
            if (sender == CursorLines) output.CursorLines = value;
            if (sender == CursorSeconds) output.CursorPageSeconds = value;
            if (sender == CursorX) output.CursorOffsetX = value;
            if (sender == CursorY) output.CursorOffsetY = value;
        });
    }

    private void OnOutputChanged(object sender, RoutedEventArgs e)
    {
        if (_readingProfile || LiveTarget.SelectedValue is not TextDestination live ||
            AnswerTarget.SelectedValue is not TextDestination answer ||
            AnswerMode.SelectedValue is not AnswerVisibility mode || AnswerDuration.SelectedItem is not int seconds) return;
        _settings.Update(settings =>
        {
            var profile = settings.ActiveProfile;
            profile.ShowAnswers = mode;
            profile.AnswerSeconds = seconds;
            profile.CopyAnswers = CopyAnswers.IsChecked == true;
            AnswerDuration.IsEnabled = mode == AnswerVisibility.Timed;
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
