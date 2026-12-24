using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Capt.App.Audio;
using Capt.Core;

namespace Capt.App.UI;

internal partial class BufferPanel : UserControl
{
    private sealed record Row(string Title, string Detail, Screenshot? Image = null, BufferedText? Text = null)
    {
        public object Attachment => (object?)Image ?? Text!;
    }

    private CaptureSession _session = null!;
    private RecordingSession _recording = null!;
    private ICaptCommands _commands = null!;
    private ISettingsStore _settings = null!;
    private bool _confirmClear;

    public BufferPanel() => InitializeComponent();

    internal void Attach(CaptureSession session, RecordingSession recording, ICaptCommands commands, ISettingsStore settings)
    {
        _session = session;
        _recording = recording;
        _commands = commands;
        _settings = settings;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _session.PropertyChanged += OnSessionChanged;
        _recording.Changed += OnRecordingChanged;
        RefreshItems();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _session.PropertyChanged -= OnSessionChanged;
        _recording.Changed -= OnRecordingChanged;
        Items.ItemsSource = null;
        TextPreview.Clear();
        ResetClear();
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CaptureSession.Buffer)) RefreshItems();
        else if (e.PropertyName is nameof(CaptureSession.AnalysisProgress) or nameof(CaptureSession.WaitingCount)
            or nameof(CaptureSession.ScreenshotHint) or nameof(CaptureSession.HasAttachments) or nameof(CaptureSession.QueueNotice)) RefreshStatus();
    }

    private static string Time(double seconds)
    {
        var time = TimeSpan.FromSeconds(seconds);
        return $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";
    }

    private static string Interval(SpeechInterval range) => $"{Time(range.Start)} – {Time(range.End)}";

    private void RefreshItems()
    {
        ResetClear();
        Profile.Text = $"Буфер · {_settings.Current.ActiveProfile.Name}";
        var buffer = _session.Buffer;
        var rows = buffer.Screenshots.Select((s, i) => new Row($"Снимок {i + 1}", $"{s.Width} × {s.Height}", Image: s))
            .Concat(buffer.Texts.Select(text => text is BufferedTranscript t
                ? new Row(t.IsFinal ? "Расшифровка" : "Фрагмент речи",
                    t.Interval is { } range ? Interval(range) : t.Recording.Date.ToString("dd.MM · HH:mm:ss"), Text: t)
                : new Row(text is SelectedText ? "Выделенный текст" : "Из буфера обмена", $"Знаков {text.Text.Length:N0}", Text: text)))
            .ToList();
        var previous = (Items.SelectedItem as Row)?.Attachment;
        var index = Items.SelectedIndex;
        var keep = rows.FindIndex(r => ReferenceEquals(r.Attachment, previous));
        Items.ItemsSource = rows;
        if (rows.Count > 0) Items.SelectedIndex = keep >= 0 ? keep : Math.Clamp(index, 0, rows.Count - 1);
        Empty.Visibility = Show(rows.Count == 0);
        Details.Visibility = Show(rows.Count > 0);
        RefreshStatus();
    }

    private void OnSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Items.SelectedItem is not Row row)
        {
            TextPreview.Clear();
            return;
        }
        Title.Text = row.Text is BufferedTranscript t ? $"{row.Title} · {t.Recording.Title}" : row.Title;
        Description.Text = row.Text is BufferedTranscript text
            ? (text.Interval is null ? "" : row.Detail + " · ") + $"Знаков {text.Text.Length:N0}"
            : row.Detail;
        TextPreview.Visibility = Show(row.Text is not null);
        TextPreview.Text = row.Text?.Text ?? "";
        TextPreview.ScrollToHome();
        RefreshActions();
    }

    private void RefreshActions()
    {
        if (Items.SelectedItem is Row row)
        {
            Remove.IsEnabled = row.Image is { } image ? _session.CanDiscard(image) : _session.CanDiscard(row.Text!);
            Hint.Text = _session.IsCapturing || _session.IsSelecting ? "Дождитесь окончания захвата."
                : !Remove.IsEnabled ? "Вложение уже назначено запросу."
                : row.Image is not null ? "Снимок хранится только в памяти. После удаления его нельзя восстановить."
                : row.Text is ClipboardAttachment ? "Удаление вложения не изменит буфер обмена Windows."
                : row.Text is SelectedText ? "Текст хранится только в памяти. В исходной программе он не изменится."
                : "Если убрать текст из буфера, запись и расшифровка останутся в истории.";
        }
        Clear.IsEnabled = !_session.IsCapturing && !_session.IsSelecting &&
            (_session.HasAttachments || _recording.CanExcludePending);
        Send.IsEnabled = _recording.CanSend(_session);
    }

    private void OnRecordingChanged()
    {
        if (Exclude.IsVisible != _recording.CanExcludePending) ResetClear();
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        RefreshActions();
        RecordingBar.Visibility = Show(_recording.Phase != RecordingPhase.Idle);
        Exclude.Visibility = Show(_recording.CanExcludePending);
        var interval = _recording.CurrentInterval is { } live ? " · " + Interval(live) : "";
        var shortcut = _session.ShortcutOrTitle(CaptAction.SendTranscript);
        EmptyHint.Text = "Сделайте снимок без автоотправки или добавьте текст из буфера обмена Windows " +
            $"({_session.ShortcutOrTitle(CaptAction.AttachClipboardText)})" +
            (_session.AutoSendSelection ? "" : $" либо выделенный в другой программе ({_session.ShortcutOrTitle(CaptAction.TakeSelectedText)})") +
            $". Во время записи {shortcut} добавит новые фразы.";
        Send.ToolTip = $"{shortcut} · Отправить вложения и новые фразы до нажатия";
        RecordingInfo.Text = _recording.Phase switch
        {
            RecordingPhase.Recording => "Идёт запись" + interval + $" · {shortcut} отправит новые фразы до нажатия",
            RecordingPhase.Starting => "Запуск записи…",
            RecordingPhase.Skipping => "Сохраняю исходную расшифровку…",
            _ when _recording.AnalyzeAfterStop => "Распознаю речь для отправки" + interval,
            _ when _recording.CanExcludePending => "Распознаю речь для буфера" + interval,
            _ => "Запись останется в истории"
        };
        Progress.Text = _session.AnalysisProgress ?? _session.ErrorMessage ?? _session.QueueNotice ??
            (_session.Answer is not null ? "Ответ готов" : _session.CanRetryAnalysis ? "Запрос отменён" :
                _session.HasAttachments ? "Готово к отправке" : "Нет активных запросов");
        var parts = new List<string>();
        if (_session.ActiveBufferLabel is { } label) parts.Add(label);
        if (_session.ActiveSpeechInterval is { } speech) parts.Add(Interval(speech));
        if (_session.WaitingLabel is { } waiting) parts.Add(waiting);
        ProgressDetail.Text = parts.Count > 0 ? string.Join(" · ", parts)
            : $"{shortcut} · Вложения и новые фразы одним запросом";
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (Items.SelectedItem is not Row row) return;
        if (row.Image is { } image) _session.Discard(image);
        else _session.Discard(row.Text!);
    }

    private void ResetClear()
    {
        _confirmClear = false;
        Clear.Content = "Очистить буфер";
    }

    private void OnClearLostFocus(object sender, RoutedEventArgs e) => ResetClear();

    private void OnClear(object sender, RoutedEventArgs e)
    {
        if (!_confirmClear)
        {
            _confirmClear = true;
            Clear.Content = "Подтвердить очистку";
            return;
        }
        ResetClear();
        ExcludePending();
        _session.ClearBuffer();
    }

    private void OnExclude(object sender, RoutedEventArgs e) => ExcludePending();

    private void ExcludePending()
    {
        if (_recording.CanExcludePending && _recording.CurrentRecording is { } entry)
            _recording.ExcludeFinal(entry);
    }

    private void OnSend(object sender, RoutedEventArgs e) => _commands.Perform(CaptAction.SendTranscript);
    private void OnAnswer(object sender, RoutedEventArgs e) => _commands.ShowAnswerWindow();
}
