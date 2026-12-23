using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Capt.App.Audio;

namespace Capt.App.UI;

internal partial class RecordingSourceWindow : CaptWindow
{
    private readonly RecordingSession _recording;

    public RecordingSourceWindow(RecordingSession recording)
    {
        _recording = recording;
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                recording.Changed += Refresh;
                Refresh();
                Sources.Focus();
            }
            else recording.Changed -= Refresh;
        };
    }

    internal void Refresh()
    {
        if (!_recording.CanConfigure)
        {
            Hide();
            return;
        }
        Hint.Text = _recording.Status;
        var preferred = _recording.PreferredProcessName;
        Sources.ItemsSource = _recording.AvailableSources.OrderByDescending(source => source.Matches(preferred)).ToArray();
        Sources.SelectedIndex = -1;
        Empty.Visibility = Sources.HasItems ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        StartButton.IsEnabled = Sources.SelectedItem is AudioSource;

    private void OnRefresh(object sender, RoutedEventArgs e) => _recording.RefreshSources();

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        if (Sources.SelectedItem is AudioSource choice)
            await _recording.StartFromProfileAsync(choice);
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Hide();

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Hide();
    }
}
