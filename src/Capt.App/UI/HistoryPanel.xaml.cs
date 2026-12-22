using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Capt.App.Audio;
using Capt.Core;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;

namespace Capt.App.UI;

internal partial class HistoryPanel : UserControl
{
    private CaptureSession Session => (CaptureSession)DataContext;
    private RecordingEntry? Entry => Entries.SelectedItem as RecordingEntry;
    private RecordingDocument? Document => Versions.SelectedItem as RecordingDocument;
    private string? _preferredDocument;
    private string? _text;
    private int _revision;

    internal string MusicFolder { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
    internal RecordingSession? Live { get; set; }
    internal Action? OpenAnswer { get; set; }
    internal Task Loading { get; private set; } = Task.CompletedTask;

    public HistoryPanel() => InitializeComponent();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Session.PropertyChanged += SessionChanged;
        if (Live is not null) Live.RecordingFinished += OnRecordingFinished;
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Session.PropertyChanged -= SessionChanged;
        if (Live is not null) Live.RecordingFinished -= OnRecordingFinished;
    }

    private void OnRecordingFinished() => Refresh();

    private void SessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Session.SavedSummary) && Session.SavedSummary is { } path &&
            Entry is { } entry && path.StartsWith(entry.Stem + ".summary-", StringComparison.OrdinalIgnoreCase))
            Refresh(path);
        if (e.PropertyName is nameof(Session.IsIdle) or nameof(Session.IsUpdatingKey) or nameof(Session.Provider))
            UpdateActions();
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => Refresh();

    internal void Refresh(string? preferred = null)
    {
        var selected = Entry?.Stem;
        _preferredDocument = preferred ?? Document?.Path;
        try
        {
            var entries = RecordingEntry.List(MusicFolder, Live?.ActiveWav);
            Entries.ItemsSource = entries;
            Entries.SelectedItem = entries.Find(r => r.Stem == selected) ?? entries.FirstOrDefault();
            EmptyText.Text = "Здесь появятся завершённые записи.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Entries.ItemsSource = null;
            EmptyText.Text = "Не удалось открыть историю. " + ex.Message;
        }
        finally { _preferredDocument = null; }
    }

    private void OnEntry(object sender, SelectionChangedEventArgs e)
    {
        Versions.ItemsSource = null;
        Preview.Clear();
        _text = null;
        UpdateActions();
        Empty.Visibility = Entry is null ? Visibility.Visible : Visibility.Collapsed;
        Details.Visibility = Entry is null ? Visibility.Collapsed : Visibility.Visible;
        if (Entry is not { } entry) return;
        try
        {
            var docs = entry.Documents();
            Versions.ItemsSource = docs;
            Versions.SelectedItem = docs.Find(d => d.Path == _preferredDocument) ?? docs.FirstOrDefault();
            if (docs.Count == 0) Notice.Text = "У этой записи есть только аудио. Файл можно открыть из папки.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notice.Text = "Не удалось открыть запись. " + ex.Message;
        }
    }

    private void OnVersion(object sender, SelectionChangedEventArgs e) => Loading = LoadDocumentAsync(++_revision);

    private async Task LoadDocumentAsync(int revision)
    {
        _text = null;
        Preview.Clear();
        UpdateActions();
        if (Document is not { } doc) return;
        Notice.Text = "Загружаю текст…";
        try
        {
            var text = await RecordingEntry.ReadAsync(doc);
            if (revision != _revision) return;
            _text = text;
            Preview.Text = text;
            Preview.ScrollToHome();
            UpdateActions();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (revision == _revision) Notice.Text = "Не удалось прочитать файл. " + ex.Message;
        }
    }

    private void UpdateActions()
    {
        DeleteRecording.IsEnabled = Entry is { } entry && Session.CanRemoveRecording(entry);
        Export.IsEnabled = !string.IsNullOrWhiteSpace(_text);
        FormatRow.Visibility = Document is { IsSummary: false } ? Visibility.Visible : Visibility.Collapsed;
        Analyze.IsEnabled = Export.IsEnabled && Document is { IsSummary: false } &&
            CaptAction.SendTranscript.IsEnabled(Session);
        if (_text is null) return;
        Notice.Text = !Export.IsEnabled ? "В файле нет текста." : Document is { IsSummary: true }
            ? "Конспект сохранён рядом с записью. Для нового анализа выберите расшифровку."
            : $"{Session.Provider} получит только выбранный текст. Конспект сохранится рядом с записью.";
    }

    private async void OnAnalyze(object sender, RoutedEventArgs e)
    {
        if (!Analyze.IsEnabled || _text is not { } text || Entry is not { } entry) return;
        OpenAnswer?.Invoke();
        await Session.SendTranscriptAsync(text, entry);
    }

    private void OnAnswer(object sender, RoutedEventArgs e) => OpenAnswer?.Invoke();

    private void OnFolder(object sender, RoutedEventArgs e)
    {
        if (Entry is not { } entry) return;
        try { Process.Start(new ProcessStartInfo(entry.Folder) { UseShellExecute = true }); }
        catch (Win32Exception error) { Notice.Text = error.Message; }
    }

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (_text is not { } text || Entry is not { } entry || Document is not { } doc) return;
        if (Platform.WindowPrivacy.Current.Enabled && !PrivateDialog.Confirm(Window.GetWindow(this),
                "Экспорт в Markdown", "Системное окно сохранения может показать зрителям имена файлов и папок. " +
                "Откройте его после завершения демонстрации экрана.", "Открыть")) return;
        var dialog = new SaveFileDialog
        {
            Title = "Экспорт в Markdown", Filter = "Markdown (*.md)|*.md", DefaultExt = ".md",
            FileName = Path.GetFileNameWithoutExtension(doc.Path) + "-export.md",
            InitialDirectory = entry.Folder, OverwritePrompt = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            if (!dialog.FileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(dialog.FileName, doc.Path, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Выберите отдельный файл с расширением .md.");
            await File.WriteAllTextAsync(dialog.FileName, entry.Markdown(doc, text));
            if (Document == doc) Notice.Text = "Сохранено в " + dialog.FileName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (Document == doc) Notice.Text = "Не удалось сохранить файл. " + ex.Message;
        }
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (Entry is not { } entry || !Session.CanRemoveRecording(entry)) return;
        try
        {
            var files = entry.FilesForRemoval();
            if (files.Count == 0) { Refresh(); return; }
            var confirmed = PrivateDialog.Confirm(Window.GetWindow(this), "Удаление записи",
                $"Переместить запись от {entry.Title} в корзину?\n\n" +
                string.Join("\n", files.Select(Path.GetFileName)), "В корзину");
            if (!confirmed || !Session.CanRemoveRecording(entry) || entry != Entry) return;
            if (!files.SequenceEqual(entry.FilesForRemoval()))
                throw new IOException("Состав записи изменился. Обновите список.");
            foreach (var path in files)
                FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
            Live?.ForgetRecording(entry);
            Session.RecordingRemoved(entry);
            Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or Win32Exception)
        {
            Refresh();
            Notice.Text = "Удаление не завершено. " + ex.Message;
        }
    }
}
