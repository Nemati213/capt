using System.Windows;
using System.Windows.Controls;
using Capt.App.Audio;

namespace Capt.App.UI;

internal partial class TranscriptionPanel : UserControl
{
    private RecordingSession _session = null!;
    private bool _refreshing;

    public TranscriptionPanel() => InitializeComponent();

    internal void Attach(RecordingSession session)
    {
        _session = session;
        session.Changed += Refresh;
        session.TranscriptChanged += UpdateText;
        UpdateText(null);
        Refresh();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_session.CanConfigure && Source.Items.Count == 0) RefreshSources();
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => RefreshSources();

    private void RefreshSources()
    {
        _refreshing = true;
        try
        {
            Source.ItemsSource = _session.RefreshSources();
            Source.SelectedItem = _session.Source;
        }
        finally { _refreshing = false; }
    }

    private void OnSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing || _session is null || LanguagePicker.SelectedItem is not ComboBoxItem language) return;
        _session.Configure(Source.SelectedItem as AudioSource, (string)language.Tag);
    }

    private void Refresh()
    {
        Status.Text = _session.Status;
        Source.IsEnabled = RefreshButton.IsEnabled = LanguagePicker.IsEnabled = _session.CanConfigure;
        RecordButton.IsEnabled = _session.CanExecute;
        RecordButton.Content = _session.CommandTitle;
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
