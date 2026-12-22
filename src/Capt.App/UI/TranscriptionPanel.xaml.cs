using System.Windows;
using System.Windows.Controls;
using Capt.App.Audio;
using Capt.Core;

namespace Capt.App.UI;

internal partial class TranscriptionPanel : UserControl
{
    private RecordingSession _session = null!;

    public TranscriptionPanel() => InitializeComponent();

    internal void Attach(RecordingSession session)
    {
        _session = session;
        Picker.Attach(session);
        session.Changed += Refresh;
        session.TranscriptChanged += UpdateText;
        UpdateText(null);
        Refresh();
    }

    private string? _recordingShortcut;
    internal string RecordingShortcut
    {
        set
        {
            _recordingShortcut = value;
            Refresh();
        }
    }

    private void Refresh()
    {
        Status.Text = _session.Status;
        RecordButton.IsEnabled = _session.CanExecute;
        RecordButton.Content = _session.CommandTitle;
        RecordButton.ToolTip = _session.CanToggle ? _recordingShortcut : null;
        var recording = _session.Phase == RecordingPhase.Recording;
        RecordingMark.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = recording ? "Жду первую фразу" : "Здесь появится текст речи";
        EmptyHint.Text = recording ? "Текст появится после первой паузы в речи."
            : "Выберите приложение, в котором идёт звук, и начните запись" +
              (_recordingShortcut is null ? "." : $" · {_recordingShortcut}");
    }

    private void UpdateText(string? addition)
    {
        if (addition is null) Transcript.Text = _session.CurrentTranscript;
        else
        {
            Transcript.AppendText(addition);
            Transcript.ScrollToEnd();
        }
        Empty.Visibility = Transcript.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnRecord(object sender, RoutedEventArgs e) => await _session.ExecuteAsync();
}
