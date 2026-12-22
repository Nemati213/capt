using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Capt.App.Audio;
using Capt.Core;

namespace Capt.App.UI;

internal partial class WorkspaceWindow : CaptWindow
{
    private readonly CaptureSession _session;
    private readonly ICaptCommands _commands;
    private readonly RecordingSession _recording;
    private bool _loadingPrompts;

    public WorkspaceWindow(CaptureSession session, ICaptCommands commands, ISettingsStore settings, TickerPresenter ticker,
                           RecordingSession recording)
    {
        _session = session;
        _commands = commands;
        InitializeComponent();
        Result.Ticker = ticker;
        Result.Commands = commands;
        Result.Embed();
        _recording = recording;
        Transcription.Attach(recording);
        Attachments.Attach(session, recording, commands, settings);
        History.Live = recording;
        History.OpenAnswer = commands.ShowAnswerWindow;
        DataContext = session;
        RefreshShortcuts();
        RefreshPrompts();
        WindowPlacement.Attach(this, "CaptWorkspace", settings);

        session.PropertyChanged += OnSessionChanged;
        recording.Changed += RefreshTranscriptButton;
        recording.TranscriptChanged += _ => RefreshTranscriptButton();
        Refresh();
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CaptureSession.ScreenshotHint)) RefreshShortcuts();
        if (e.PropertyName is nameof(CaptureSession.SystemPrompts) or nameof(CaptureSession.ActiveSystemPrompt)) RefreshPrompts();
        Refresh();
    }

    private void RefreshShortcuts()
    {
        SettingsButton.ToolTip = $"Настройки Capt · {_session.ShortcutOrTitle(CaptAction.Settings)}";
        RegionButton.ToolTip = $"Выделить область мышью · {_session.ShortcutOrTitle(CaptAction.CaptureRegion)}";
        ScreenButton.ToolTip = $"Снять основной экран · {_session.ShortcutOrTitle(CaptAction.CaptureScreen)}";
        EmptyHint.Text = $"Область — {_session.ShortcutOrTitle(CaptAction.CaptureRegion)}, " +
            $"весь экран — {_session.ShortcutOrTitle(CaptAction.CaptureScreen)}";
        SendButton.ToolTip = $"Отправить снимок · {_session.ShortcutOrTitle(CaptAction.Send)}";
        SendTranscriptButton.ToolTip = $"{_session.ShortcutOrTitle(CaptAction.SendTranscript)} · Снимки, тексты и новые фразы до нажатия. " +
            "После остановки добавляется остаток расшифровки.";
        Transcription.RecordingShortcut = _session.ShortcutOrTitle(CaptAction.ToggleRecording);
    }

    private void RefreshPrompts()
    {
        _loadingPrompts = true;
        PromptPicker.ItemsSource = _session.SystemPrompts.Prepend(SettingsWindow.NoPrompt).ToArray();
        PromptPicker.SelectedItem = _session.ActiveSystemPrompt ?? SettingsWindow.NoPrompt;
        PromptPicker.Visibility = Show(_session.SystemPrompts.Count > 0);
        _loadingPrompts = false;
    }

    private void OnPromptSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingPrompts || PromptPicker.SelectedItem is not SystemPrompt prompt) return;
        _session.SelectSystemPrompt(prompt == SettingsWindow.NoPrompt ? null : prompt.Id);
    }

    private void RefreshTranscriptButton() =>
        SendTranscriptButton.IsEnabled = _recording.CanSend(_session);

    /// <summary>Shows one state per area, in the same priority as the macOS view.</summary>
    private void Refresh()
    {
        RefreshTranscriptButton();
        PromptHint.Text = _session.ActiveSystemPrompt is { } prompt
            ? $"Системный промпт «{prompt.Name}» будет отправлен даже без вопроса."
            : "Если оставить поле пустым, модель опишет снимок.";

        var capturing = _session.IsCapturing;
        CapturingPanel.Visibility = Show(capturing);
        PreviewImage.Visibility = Show(!capturing && _session.Screenshot is not null);
        EmptyPanel.Visibility = Show(!capturing && _session.Screenshot is null);
        ScreenshotSize.Visibility = Show(_session.Screenshot is not null);
        Browse.Visibility = Show(_session.ScreenshotPosition is not null || _session.CanBrowseScreenshots);
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void OnShortcutGuide(object sender, RoutedEventArgs e) => _commands.ShowShortcutGuide();
    private void OnShowAnswer(object sender, RoutedEventArgs e) => _commands.ShowAnswerWindow();
    private void OnSettings(object sender, RoutedEventArgs e) => _commands.Perform(CaptAction.Settings);
    private void OnCaptureRegion(object sender, RoutedEventArgs e) => _commands.Perform(CaptAction.CaptureRegion);
    private void OnCaptureScreen(object sender, RoutedEventArgs e) => _commands.Perform(CaptAction.CaptureScreen);
    private void OnSend(object sender, RoutedEventArgs e) => _commands.Perform(CaptAction.Send);
    private void OnDiscardScreenshot(object sender, RoutedEventArgs e) => _session.DiscardScreenshot();
    private void OnPreviousScreenshot(object sender, RoutedEventArgs e) => _session.BrowseScreenshots();
    private void OnNextScreenshot(object sender, RoutedEventArgs e) => _session.BrowseScreenshots(forward: true);
    private void OnSendTranscript(object sender, RoutedEventArgs e) => _commands.Perform(CaptAction.SendTranscript);
    private void OnCancelAnalysis(object sender, RoutedEventArgs e) => _session.CancelAnalysis();
}

internal sealed class Negate : IValueConverter
{
    public static readonly Negate Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not true;
}
