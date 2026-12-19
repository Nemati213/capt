using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Capt.App.Audio;
using Capt.Core;

namespace Capt.App.UI;

internal partial class WorkspaceWindow : CaptWindow
{
    private readonly CaptureSession _session;
    private readonly ICaptCommands _commands;
    private readonly RecordingSession _recording;

    public WorkspaceWindow(CaptureSession session, ICaptCommands commands, ISettingsStore settings, TickerPresenter ticker,
                           RecordingSession recording)
    {
        _session = session;
        _commands = commands;
        InitializeComponent();
        Result.Ticker = ticker;
        _recording = recording;
        Transcription.Attach(recording);
        Attachments.Attach(session, recording, commands, settings);
        History.Live = recording;
        History.OpenAnswer = commands.ShowAnswerWindow;
        DataContext = session;
        SettingsButton.ToolTip = $"Настройки Capt ({CaptAction.Settings.Shortcut()})";
        SendButton.ToolTip = $"Отправить снимок ({CaptAction.Send.Shortcut()})";
        WindowPlacement.Attach(this, "CaptWorkspace", settings);

        session.PropertyChanged += OnSessionChanged;
        recording.Changed += RefreshTranscriptButton;
        recording.TranscriptChanged += _ => RefreshTranscriptButton();
        Refresh();
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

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
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void OnShortcutGuide(object sender, RoutedEventArgs e) => _commands.ShowShortcutGuide();
    private void OnShowAnswer(object sender, RoutedEventArgs e) => _commands.ShowAnswerWindow();
    private void OnSettings(object sender, RoutedEventArgs e) => _commands.Perform(CaptAction.Settings);
    private void OnCaptureRegion(object sender, RoutedEventArgs e) => _commands.Perform(CaptAction.CaptureRegion);
    private void OnCaptureScreen(object sender, RoutedEventArgs e) => _commands.Perform(CaptAction.CaptureScreen);
    private void OnSend(object sender, RoutedEventArgs e) => _commands.Perform(CaptAction.Send);
    private void OnDiscardScreenshot(object sender, RoutedEventArgs e) => _session.DiscardScreenshot();
    private void OnBrowseScreenshots(object sender, RoutedEventArgs e) => _session.BrowseScreenshots();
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
