namespace Capt.Core;

public sealed record BufferedTranscript(RecordingEntry Recording, string Text);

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
    internal bool Remove(RecordingEntry entry) => _texts.RemoveAll(t =>
        string.Equals(t.Recording.Stem, entry.Stem, StringComparison.OrdinalIgnoreCase)) > 0;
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
    public bool ScreenshotBufferFull => Buffer.Screenshots.Count >= _settings.Current.ActiveProfile.ScreenshotLimit;
    public string BufferLabel => $"Снимки {Buffer.Screenshots.Count}/{_settings.Current.ActiveProfile.ScreenshotLimit}" +
        $" · Тексты {Buffer.Transcripts.Count}" +
        (!AutoSendScreenshots && ScreenshotBufferFull ? " · Лимит снимков исчерпан" : "");
    public string ScreenshotHint => AutoSendScreenshots
        ? $"Новые снимки сразу отправляются в {Provider}."
        : $"Ctrl+Alt+Enter отправит только выбранный снимок в {Provider}.";

    public bool CanDiscardScreenshot => Screenshot is { } image && Buffer.Screenshots.Contains(image) &&
        !ImageSubmitted(image) && _captureActivity is null;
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

    private void RemoveBufferedTranscript(RecordingEntry entry)
    {
        foreach (var buffer in _buffers.Values)
            if (buffer.Remove(entry)) { RaiseBuffer(); break; }
    }

    public void DiscardScreenshot()
    {
        if (CanDiscardScreenshot) RemoveBufferedScreenshot(Screenshot!, discard: true);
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
