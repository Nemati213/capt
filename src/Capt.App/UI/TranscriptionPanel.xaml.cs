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

    private void Refresh()
    {
        Status.Text = _session.Status;
        RecordButton.IsEnabled = _session.CanExecute;
        RecordButton.Content = _session.CommandTitle;
        RecordButton.ToolTip = _session.CanToggle ? CaptAction.ToggleRecording.Shortcut() : null;
    }

    private void UpdateText(string? addition)
    {
        if (addition is null) Transcript.Text = _session.CurrentTranscript;
        else
        {
            Transcript.AppendText(addition);
            Transcript.ScrollToEnd();
        }
    }

    private async void OnRecord(object sender, RoutedEventArgs e) => await _session.ExecuteAsync();
}
