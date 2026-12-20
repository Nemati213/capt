namespace Capt.Core;

public readonly record struct SpeechInterval(double Start, double End);
public sealed record SpeechFragment(string Text, SpeechInterval? Interval = null);
public sealed record BufferedTranscript(RecordingEntry Recording, string Text, bool IsFinal = true,
    SpeechInterval? Interval = null);

/// <summary>Manual attachments only. Contents are never serialized with profile settings.</summary>
public sealed class RequestBuffer
{
    private readonly List<Screenshot> _images = [];
    private readonly List<BufferedTranscript> _texts = [];
    public IReadOnlyList<Screenshot> Screenshots { get; }
    public IReadOnlyList<BufferedTranscript> Transcripts { get; }

    internal RequestBuffer()
    {
        Screenshots = _images.AsReadOnly();
        Transcripts = _texts.AsReadOnly();
    }

    internal void Add(Screenshot image) => _images.Add(image);
    internal void Add(BufferedTranscript text) => _texts.Add(text);
    internal bool Remove(Screenshot image) => _images.Remove(image);
    internal bool Remove(BufferedTranscript text)
    {
        // Equal words from the same recording can belong to distinct attachments.
        var index = _texts.FindIndex(t => ReferenceEquals(t, text));
        if (index < 0) return false;
        _texts.RemoveAt(index);
        return true;
    }
    internal void Restore(BufferAnalysis request, RecordingEntry? removed)
    {
        _images.InsertRange(0, request.Images.Where(image => !_images.Contains(image)));
        var saved = request.Saved.Where(t => t.Recording.Stem != removed?.Stem).ToList();
        if (request.Fragment is { } fragment && fragment.Recording.Stem != removed?.Stem)
            saved.Add(fragment);
        _texts.InsertRange(0, saved);
    }
    internal bool Remove(RecordingEntry entry, bool finalOnly) => _texts.RemoveAll(t =>
        (!finalOnly || t.IsFinal) && string.Equals(t.Recording.Stem, entry.Stem, StringComparison.OrdinalIgnoreCase)) > 0;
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
    public bool HasAttachments => Buffer.Screenshots.Any(s => !ImageSubmitted(s)) ||
        Buffer.Transcripts.Any(t => !t.IsFinal || !HasFinalAnalysis(t.Recording));

    public Task FlushAsync(TranscriptTarget target, Action onStarting, RecordingEntry? entry = null,
                          Task<SpeechFragment>? pending = null, bool final = false)
    {
        if (!CanQueueText) return Task.CompletedTask;
        var buffer = Buffer;
        var images = buffer.Screenshots.Where(s => !ImageSubmitted(s)).ToArray();
        var texts = buffer.Transcripts.Where(t => !t.IsFinal || !HasFinalAnalysis(t.Recording)).ToArray();
        if (images.Length == 0 && texts.Length == 0 &&
            (pending is null || pending.IsCompletedSuccessfully && string.IsNullOrWhiteSpace(pending.Result.Text)))
            return Task.CompletedTask;
        var job = new BufferAnalysis(_settings.Current.ActiveProfileId, images, texts, entry, pending, final,
            target, ManualTarget, Prompt, ActiveSystemPrompt?.Text);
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
        $" · Тексты {Buffer.Transcripts.Count}" +
        (!AutoSendScreenshots && ScreenshotBufferFull ? " · Лимит снимков исчерпан" : "");
    public string ScreenshotHint => AutoSendScreenshots
        ? $"Новые снимки сразу отправляются в {Provider}."
        : $"{ShortcutOrTitle(CaptAction.Send)} — выбранный снимок в {Provider}. " +
          $"{ShortcutOrTitle(CaptAction.SendTranscript)} — весь буфер и новые фразы.";

    public void RefreshShortcutHints() => Raise(nameof(ScreenshotHint));

    public string ShortcutOrTitle(CaptAction action) => _settings.Current.Shortcuts.Label(action) ?? $"«{action.Title()}»";

    public event Action<RecordingEntry>? FinalDiscarded;
    public bool CanDiscardScreenshot => Screenshot is { } image && CanDiscard(image);
    public bool CanDiscard(Screenshot image) => !_stopping && _captureActivity is null &&
        Buffer.Screenshots.Contains(image) && !ImageSubmitted(image);
    public bool CanDiscard(BufferedTranscript text) => !_stopping && _captureActivity is null &&
        Buffer.Transcripts.Any(t => ReferenceEquals(t, text)) && (!text.IsFinal || !HasFinalAnalysis(text.Recording));

    public void Discard(Screenshot image)
    {
        if (CanDiscard(image)) RemoveBufferedScreenshot(image, discard: true);
    }

    public void Discard(BufferedTranscript text)
    {
        if (!CanDiscard(text) || !Buffer.Remove(text)) return;
        if (text.IsFinal) FinalDiscarded?.Invoke(text.Recording);
        RaiseBuffer();
    }

    public void ClearBuffer()
    {
        if (_stopping || _captureActivity is not null) return;
        var buffer = Buffer;
        var images = buffer.Screenshots.Where(s => !ImageSubmitted(s)).ToArray();
        var texts = buffer.Transcripts.Where(t => !t.IsFinal || !HasFinalAnalysis(t.Recording)).ToArray();
        foreach (var image in images) buffer.Remove(image);
        foreach (var text in texts) buffer.Remove(text);
        if (Screenshot is { } preview && images.Contains(preview)) Screenshot = buffer.Screenshots.LastOrDefault();
        if (_retry?.Source is AnalysisSource.Screen retry && images.Contains(retry.Image)) ForgetRetry();
        foreach (var text in texts.Where(t => t.IsFinal)) FinalDiscarded?.Invoke(text.Recording);
        RaiseBuffer();
    }

    public bool CanBrowseScreenshots => _captureActivity is null && Buffer.Screenshots.Any(s => s != Screenshot);

    public void BrowseScreenshots()
    {
        if (!CanBrowseScreenshots) return;
        var shots = Buffer.Screenshots;
        var i = shots.Count - 1;
        while (i >= 0 && shots[i] != Screenshot) i--;
        Screenshot = shots[i <= 0 ? shots.Count - 1 : i - 1];
    }

    public void RefreshBufferProfile()
    {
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
        RaiseBuffer();
    }

    private void RaiseBuffer()
    {
        Raise(nameof(HasAttachments));
        Raise(nameof(Buffer));
        Raise(nameof(BufferLabel));
        Raise(nameof(ScreenshotBufferFull));
        Raise(nameof(CanCapture));
        Raise(nameof(CanSend));
        Raise(nameof(CanDiscardScreenshot));
        Raise(nameof(CanBrowseScreenshots));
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
