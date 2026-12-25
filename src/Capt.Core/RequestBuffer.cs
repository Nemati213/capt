namespace Capt.Core;

public readonly record struct SpeechInterval(double Start, double End);
public sealed record SpeechFragment(string Text, SpeechInterval? Interval = null);
public abstract record BufferedText(string Text);
public sealed record ClipboardAttachment(string Text) : BufferedText(Text);
public sealed record SelectedText(string Text) : BufferedText(Text);
/// <summary>The profile and the consent to send, as they were when the selection was requested.</summary>
public readonly record struct SelectionTicket(Guid ProfileId, bool Send);
public sealed record BufferedTranscript(RecordingEntry Recording, string Text, bool IsFinal = true,
    SpeechInterval? Interval = null) : BufferedText(Text);

/// <summary>Manual attachments only. Contents are never serialized with profile settings.</summary>
public sealed class RequestBuffer
{
    private readonly List<Screenshot> _images = [];
    private readonly List<BufferedText> _texts = [];
    // Arrival order across both lists. Restored attachments go before everything still in the buffer.
    private readonly Dictionary<object, long> _order = new(ReferenceEqualityComparer.Instance);
    private long _next, _first;
    public IReadOnlyList<Screenshot> Screenshots { get; }
    public IReadOnlyList<BufferedText> Texts { get; }
    public IReadOnlyList<BufferedTranscript> Transcripts => _texts.OfType<BufferedTranscript>().ToArray();
    internal long OrderOf(object item) => _order[item];

    internal RequestBuffer()
    {
        Screenshots = _images.AsReadOnly();
        Texts = _texts.AsReadOnly();
    }

    internal void Add(Screenshot image)
    {
        _images.Add(image);
        _order[image] = ++_next;
    }

    internal void Add(BufferedText text)
    {
        _texts.Add(text);
        _order[text] = ++_next;
    }

    internal bool Remove(Screenshot image)
    {
        if (!_images.Remove(image)) return false;
        _order.Remove(image);
        return true;
    }

    internal bool Remove(BufferedText text)
    {
        // Equal words from the same recording can belong to distinct attachments.
        var index = _texts.FindIndex(t => ReferenceEquals(t, text));
        if (index < 0) return false;
        _texts.RemoveAt(index);
        _order.Remove(text);
        return true;
    }

    internal void Restore(BufferAnalysis request, RecordingEntry? removed)
    {
        // Keep the original order across screenshots, speech and clipboard text for "remove last".
        var restored = request.ArrivalOrder.Where(item => item switch
        {
            Screenshot image => !_images.Contains(image),
            BufferedTranscript speech => speech.Recording.Stem != removed?.Stem,
            _ => true
        }).ToList();
        if (!request.Recent && request.Fragment is { } fragment && fragment.Recording.Stem != removed?.Stem)
            restored.Add(fragment);
        _images.InsertRange(0, restored.OfType<Screenshot>());
        _texts.InsertRange(0, restored.OfType<BufferedText>());
        for (var i = restored.Count - 1; i >= 0; i--) _order[restored[i]] = --_first;
    }

    internal bool Remove(RecordingEntry entry, bool finalOnly)
    {
        var removed = _texts.OfType<BufferedTranscript>().Where(t => (!finalOnly || t.IsFinal) &&
            string.Equals(t.Recording.Stem, entry.Stem, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var text in removed) Remove(text);
        return removed.Count > 0;
    }

    /// <summary>The most recently added attachment that passes the filter.</summary>
    internal object? Latest(Func<object, bool> eligible) =>
        _order.Where(pair => eligible(pair.Key)).OrderByDescending(pair => pair.Value).Select(pair => pair.Key)
            .FirstOrDefault();
}

public sealed partial class CaptureSession
{
    private readonly Dictionary<Guid, RequestBuffer> _buffers = [];
    private Guid _previewProfile;

    public RequestBuffer Buffer
    {
        get
        {
            var id = _settings.Current.ActiveProfileId;
            if (!_buffers.TryGetValue(id, out var buffer)) _buffers[id] = buffer = new();
            return buffer;
        }
    }

    public bool AutoSendScreenshots => _settings.Current.ActiveProfile.AutoSendScreenshots;
    public bool AutoSendSelection => _settings.Current.ActiveProfile.AutoSendSelection;
    private bool Available(BufferedText text) =>
        text is not BufferedTranscript { IsFinal: true } final || !HasFinalAnalysis(final.Recording);

    public bool HasAttachments => Buffer.Screenshots.Any(s => !ImageSubmitted(s)) ||
        Buffer.Texts.Any(Available);

    public Task FlushAsync(TranscriptTarget target, Action onStarting, RecordingEntry? entry = null,
                          Task<SpeechFragment>? pending = null, bool final = false)
    {
        if (!CanQueueText) return Task.CompletedTask;
        var buffer = Buffer;
        var images = buffer.Screenshots.Where(s => !ImageSubmitted(s)).ToArray();
        var texts = buffer.Texts.Where(Available).ToArray();
        if (images.Length == 0 && texts.Length == 0 &&
            (pending is null || pending.IsCompletedSuccessfully && string.IsNullOrWhiteSpace(pending.Result.Text)))
            return Task.CompletedTask;
        var job = new BufferAnalysis(_settings.Current.ActiveProfileId, images, texts, buffer.OrderOf, entry, pending, final,
            target, ManualTarget, Prompt, ActiveSystemPrompt?.Text);
        return Submit(job, buffer, images, texts, onStarting);
    }

    /// <summary>
    /// Sends a typed question with everything in the buffer, or alone when the buffer is empty. New phrases of a
    /// recording are not included. Speech in the buffer still goes to the provider in <paramref name="target"/>.
    /// </summary>
    public Task AskAsync(string question, TranscriptTarget target, Action onStarting)
    {
        if (!CanQueueText || string.IsNullOrWhiteSpace(question)) return Task.CompletedTask;
        return SubmitBuffer(target, question, null, null, onStarting);
    }

    public int RecentSeconds => _settings.Current.ActiveProfile.RecentSeconds;

    /// <summary>The same last minutes are already on their way, so a repeated press must not pay for them again.</summary>
    public bool IsSendingRecent => !HasAttachments && _waiting.Select(item => item.Job).Append(_active)
        .Any(job => job is BufferAnalysis { Recent: true, Asked: false, Images.Count: 0, SavedCount: 0 });

    /// <summary>
    /// Sends the end of a running recording with everything in the buffer. A typed <paramref name="question"/>
    /// replaces the instruction for speech and is sent even when nobody spoke.
    /// </summary>
    public Task SendRecentAsync(TranscriptTarget target, RecordingEntry entry, Task<SpeechFragment> recent,
                                string? question, Action onStarting) =>
        CanQueueText ? SubmitBuffer(target, question, entry, recent, onStarting) : Task.CompletedTask;

    private Task SubmitBuffer(TranscriptTarget target, string? question, RecordingEntry? entry, Task<SpeechFragment>? recent,
                              Action onStarting)
    {
        var buffer = Buffer;
        var images = buffer.Screenshots.Where(s => !ImageSubmitted(s)).ToArray();
        var texts = buffer.Texts.Where(Available).ToArray();
        var job = new BufferAnalysis(_settings.Current.ActiveProfileId, images, texts, buffer.OrderOf, entry, recent, false,
            target, ManualTarget, question?.Trim() ?? Prompt, ActiveSystemPrompt?.Text, asked: question is not null,
            recent: recent is not null);
        return Submit(job, buffer, images, texts, onStarting);
    }

    private Task Submit(BufferAnalysis job, RequestBuffer buffer, Screenshot[] images, BufferedText[] texts, Action onStarting)
    {
        // Transfer ownership synchronously, before any provider or UI callback can start a new capture.
        foreach (var image in images) buffer.Remove(image);
        foreach (var text in texts) buffer.Remove(text);
        var task = EnqueueAnalysis(job, onStarting);
        if (Screenshot is { } preview && images.Contains(preview) && !buffer.Screenshots.Contains(preview))
            Screenshot = buffer.Screenshots.LastOrDefault();
        RaiseBuffer();
        return task;
    }

    private bool RestoreAttachments(BufferAnalysis request, RecordingEntry? removed = null)
    {
        if (_stopping || !_buffers.TryGetValue(request.ProfileId, out var buffer)) return false;
        buffer.Restore(request, removed);
        if (_settings.Current.ActiveProfileId != request.ProfileId) return true;
        Screenshot ??= buffer.Screenshots.LastOrDefault();
        RaiseBuffer();
        return true;
    }
    public bool ScreenshotBufferFull => Buffer.Screenshots.Count >= _settings.Current.ActiveProfile.ScreenshotLimit;
    public string BufferLabel => $"Снимки {Buffer.Screenshots.Count}/{_settings.Current.ActiveProfile.ScreenshotLimit}" +
        $" · Тексты {Buffer.Texts.Count}" +
        (!AutoSendScreenshots && ScreenshotBufferFull ? " · Лимит снимков исчерпан" : "");
    public string ScreenshotHint => AutoSendScreenshots
        ? $"Новые снимки сразу отправляются в {Provider}."
        : $"{ShortcutOrTitle(CaptAction.Send)} — выбранный снимок в {Provider}. " +
          $"{ShortcutOrTitle(CaptAction.SendTranscript)} — весь буфер и новые фразы.";

    public string SelectionHint => AutoSendSelection
        ? $"{ShortcutOrTitle(CaptAction.TakeSelectedText)} — выделенный текст сразу в {Provider}. Буфер не отправляется."
        : $"{ShortcutOrTitle(CaptAction.TakeSelectedText)} — выделенный текст в буфер Capt. " +
          $"{ShortcutOrTitle(CaptAction.SendTranscript)} — отправить весь буфер.";

    public string RecentHint => $"{ShortcutOrTitle(CaptAction.SendRecent)} — конец идущей записи и весь буфер. " +
        $"Метка {ShortcutOrTitle(CaptAction.SendTranscript)} не сдвигается.";

    public string QuestionFieldHint => "Здесь видны вопрос, набранный поверх программ, и состояние вопроса голосом. Цвет и непрозрачность " +
        "те же, что у ответа ИИ, но не бледнее 50 %. Чтобы подобрать вид, начните набор " +
        $"({ShortcutOrTitle(CaptAction.TypeQuestion)}) и меняйте настройки: поле обновится сразу.";

    public void RefreshShortcutHints()
    {
        Raise(nameof(QuestionFieldHint));
        Raise(nameof(RecentHint));
        Raise(nameof(ScreenshotHint));
        Raise(nameof(SelectionHint));
    }

    public string ShortcutOrTitle(CaptAction action) => _settings.Current.Shortcuts.Label(action) ?? $"«{action.Title()}»";

    public event Action<RecordingEntry>? FinalDiscarded;
    public bool CanDiscardScreenshot => Screenshot is { } image && CanDiscard(image);
    public bool CanDiscard(Screenshot image) => !_stopping && _captureActivity is null &&
        Buffer.Screenshots.Contains(image) && !ImageSubmitted(image);
    public bool CanDiscard(BufferedText text) => !_stopping && _captureActivity is null &&
        Buffer.Texts.Any(t => ReferenceEquals(t, text)) && Available(text);

    public void Discard(Screenshot image)
    {
        if (CanDiscard(image)) RemoveBufferedScreenshot(image, discard: true);
    }

    public void Discard(BufferedText text)
    {
        if (!CanDiscard(text) || !Buffer.Remove(text)) return;
        if (text is BufferedTranscript { IsFinal: true } final) FinalDiscarded?.Invoke(final.Recording);
        RaiseBuffer();
    }

    /// <summary>The newest screenshot or text that can still leave the buffer without touching a request.</summary>
    public object? LastAttachment => Buffer.Latest(item => item switch
    {
        Screenshot image => CanDiscard(image),
        BufferedText text => CanDiscard(text),
        _ => false
    });

    public bool DiscardLast()
    {
        switch (LastAttachment)
        {
            case Screenshot image: Discard(image); return true;
            case BufferedText text: Discard(text); return true;
            default: return false;
        }
    }

    public bool CanClearBuffer => !_stopping && _captureActivity is null && HasAttachments;

    public void ClearBuffer()
    {
        if (_stopping || _captureActivity is not null) return;
        var buffer = Buffer;
        var images = buffer.Screenshots.Where(s => !ImageSubmitted(s)).ToArray();
        var texts = buffer.Texts.Where(Available).ToArray();
        foreach (var image in images) buffer.Remove(image);
        foreach (var text in texts) buffer.Remove(text);
        if (Screenshot is { } preview && images.Contains(preview)) Screenshot = buffer.Screenshots.LastOrDefault();
        if (_retry?.Source is AnalysisSource.Screen retry && images.Contains(retry.Image)) ForgetRetry();
        foreach (var text in texts.OfType<BufferedTranscript>().Where(t => t.IsFinal)) FinalDiscarded?.Invoke(text.Recording);
        RaiseBuffer();
    }

    public bool CanBrowseScreenshots => _captureActivity is null && Buffer.Screenshots.Any(s => s != Screenshot);

    /// <summary>Selects the previous or next buffered screenshot, wrapping at the ends.</summary>
    public void BrowseScreenshots(bool forward = false)
    {
        if (!CanBrowseScreenshots) return;
        var shots = Buffer.Screenshots;
        var i = SelectedScreenshotIndex;
        Screenshot = i < 0 ? shots[^1] : shots[(i + (forward ? 1 : shots.Count - 1)) % shots.Count];
    }

    private int SelectedScreenshotIndex
    {
        get
        {
            var shots = Buffer.Screenshots;
            var i = shots.Count - 1;
            while (i >= 0 && shots[i] != Screenshot) i--;
            return i;
        }
    }

    /// <summary>Null when the preview is empty or shows a screenshot that has already left the buffer.</summary>
    public string? ScreenshotPosition => SelectedScreenshotIndex is >= 0 and var i
        ? $"Снимок {i + 1} из {Buffer.Screenshots.Count}" : null;

    public void RefreshBufferProfile()
    {
        if (_previewProfile != _settings.Current.ActiveProfileId)
        {
            ResetFollowUp();
            ForgetDialog();
        }
        else if (CurrentMemory is null) ForgetDialog();
        else RaiseMemory();
        foreach (var id in _buffers.Keys.Where(id => !_settings.Current.Profiles.Any(p => p.Id == id)).ToArray())
            _buffers.Remove(id);
        if (_previewProfile != _settings.Current.ActiveProfileId ||
            (!AutoSendScreenshots && Buffer.Screenshots.Count > 0 &&
             (Screenshot is null || !Buffer.Screenshots.Contains(Screenshot))))
        {
            _previewProfile = _settings.Current.ActiveProfileId;
            Screenshot = Buffer.Screenshots.LastOrDefault();
        }
        Raise(nameof(AutoSendScreenshots));
        Raise(nameof(ScreenshotHint));
        Raise(nameof(SelectionHint));
        RaiseBuffer();
    }

    private void RaiseBuffer()
    {
        Raise(nameof(HasAttachments));
        Raise(nameof(Buffer));
        Raise(nameof(BufferLabel));
        Raise(nameof(ContextLabel));
        Raise(nameof(ScreenshotBufferFull));
        Raise(nameof(CanCapture));
        Raise(nameof(CanSend));
        Raise(nameof(CanDiscardScreenshot));
        Raise(nameof(CanBrowseScreenshots));
        Raise(nameof(ScreenshotPosition));
    }

    public bool CanAttachClipboardText => !_stopping && _captureActivity is null;

    public bool AttachClipboardText(string text)
    {
        if (!CanAttachClipboardText || string.IsNullOrWhiteSpace(text)) return false;
        Buffer.Add(new ClipboardAttachment(text));
        RaiseBuffer();
        return true;
    }

    public bool CanTakeSelection => AutoSendSelection ? CanAttachClipboardText && CanQueueText : CanAttachClipboardText;

    public SelectionTicket RequestSelection() => new(_settings.Current.ActiveProfileId, AutoSendSelection);

    /// <summary>
    /// Buffers the text, or sends it alone when the profile allows that. Reading a selection takes time, so consent
    /// must hold both when the command ran and now. Returns false when nothing was kept.
    /// </summary>
    /// <param name="request">
    /// Null when the text went to the buffer. Already completed when the same text is still being sent.
    /// </param>
    public bool TakeSelection(SelectionTicket ticket, string text, Action onStarting, out Task? request)
    {
        request = null;
        if (!CanTakeSelection || ticket.ProfileId != _settings.Current.ActiveProfileId || string.IsNullOrWhiteSpace(text))
            return false;
        var buffer = Buffer; // Create it even for a send, so a rejected text has somewhere to return.
        var selection = new SelectedText(text);
        if (ticket.Send && AutoSendSelection)
        {
            // Other attachments wait for an explicit send. A rejected request returns this text to the buffer.
            var job = new BufferAnalysis(ticket.ProfileId, [], [selection], _ => 0, null, null, false,
                ManualTarget, ManualTarget, Prompt, ActiveSystemPrompt?.Text);
            // A repeated press must not pay for the same answer twice.
            var queued = _waiting.Select(item => item.Job).Append(_active).OfType<BufferAnalysis>().Any(job.SameSelection);
            request = queued ? Task.CompletedTask : EnqueueAnalysis(job, onStarting);
            return true;
        }
        buffer.Add(selection);
        RaiseBuffer();
        return true;
    }

    public void BufferTranscript(BufferedTranscript transcript)
    {
        if (_stopping || string.IsNullOrWhiteSpace(transcript.Text)) return;
        Buffer.Add(transcript);
        RaiseBuffer();
    }

    private void RemoveBufferedTranscript(RecordingEntry entry, bool finalOnly = false)
    {
        foreach (var buffer in _buffers.Values)
            if (buffer.Remove(entry, finalOnly)) { RaiseBuffer(); break; }
    }

    public void DiscardScreenshot()
    {
        if (Screenshot is { } image) Discard(image);
    }

    private void RemoveBufferedScreenshot(Screenshot image, bool discard = false)
    {
        foreach (var buffer in _buffers.Values)
        {
            if (!buffer.Remove(image)) continue;
            if (ReferenceEquals(Screenshot, image) && (discard || buffer.Screenshots.Count > 0))
                Screenshot = buffer.Screenshots.LastOrDefault();
            if (discard && _retry?.Source is AnalysisSource.Screen retry && ReferenceEquals(retry.Image, image))
                ForgetRetry();
            RaiseBuffer();
            break;
        }
    }
}
