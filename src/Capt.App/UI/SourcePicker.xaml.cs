using System.Windows;
using System.Windows.Controls;
using Capt.App.Audio;

namespace Capt.App.UI;

internal partial class SourcePicker : UserControl
{
    private RecordingSession _session = null!;
    private bool _refreshing;

    public SourcePicker() => InitializeComponent();

    internal void Attach(RecordingSession session)
    {
        _session = session;
        session.Changed += Refresh;
        Refresh();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Source.Items.Count == 0) _session.RefreshSources();
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => _session.RefreshSources();

    private void OnSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing || _session is null) return;
        if (sender == LanguagePicker && LanguagePicker.SelectedValue is string language)
            _session.SetLanguage(language);
        if (sender == Source && Source.SelectedItem is AudioSource source)
            _session.Configure(source, _session.Language);
    }

    private void Refresh()
    {
        IsEnabled = _session.CanConfigure;
        _refreshing = true;
        try
        {
            Source.ItemsSource = _session.AvailableSources;
            Source.SelectedItem = _session.Source;
            LanguagePicker.SelectedValue = _session.Language;
        }
        finally { _refreshing = false; }
    }
}
