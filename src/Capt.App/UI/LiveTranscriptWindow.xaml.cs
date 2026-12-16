using Capt.App.Audio;
using Capt.Core;

namespace Capt.App.UI;

internal partial class LiveTranscriptWindow : CaptWindow
{
    private readonly RecordingSession _recording;

    public LiveTranscriptWindow(RecordingSession recording, ISettingsStore settings)
    {
        _recording = recording;
        InitializeComponent();
        WindowPlacement.Attach(this, "CaptLiveTranscript", settings);
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                recording.TranscriptChanged += UpdateText;
                recording.Changed += UpdateStatus;
                UpdateStatus();
                UpdateText(null);
            }
            else
            {
                recording.TranscriptChanged -= UpdateText;
                recording.Changed -= UpdateStatus;
                Transcript.Clear();
            }
        };
    }

    private void UpdateStatus() => Status.Text = _recording.Status;

    private void UpdateText(string? phrase)
    {
        var follow = Transcript.VerticalOffset + Transcript.ViewportHeight >= Transcript.ExtentHeight - 1;
        if (phrase is null) Transcript.Text = _recording.CurrentTranscript;
        else Transcript.AppendText(phrase);
        if (follow || phrase is null) Transcript.ScrollToEnd();
    }
}
