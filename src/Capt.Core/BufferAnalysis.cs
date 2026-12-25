namespace Capt.Core;

/// <summary>One manual send. The only unfinished input is the audio cut made at keypress.</summary>
internal sealed class BufferAnalysis : AnalysisRequest
{
    private readonly Screenshot[] _images;
    private readonly BufferedText[] _saved;
    private readonly RecordingEntry? _recording;
    private readonly TranscriptTarget _target;
    private readonly TranscriptTarget _imageTarget;
    private readonly string _question;
    private readonly string? _imageInstruction;
    /// <summary>The user typed the question for this request, so it replaces the instruction for speech.</summary>
    internal bool Asked { get; }
    /// <summary>The speech is a copy: it stays in the recording for the next mark and never returns to the buffer.</summary>
    internal bool Recent { get; }
    private string _text = "";
    private TranscriptAnalysis? _transcript;
    internal Task<SpeechFragment>? Pending { get; private set; }
    internal bool IsFinal { get; }
    internal Guid ProfileId { get; }
    internal IReadOnlyList<Screenshot> Images => _images;
    internal IReadOnlyList<object> ArrivalOrder { get; }
    internal int SavedCount => _saved.Length;
    internal int TextCount => _saved.Length + (Fragment is null ? 0 : 1);
    private bool HasSpeech { get; set; }
    internal BufferedTranscript? Fragment { get; private set; }

    internal BufferAnalysis(Guid profileId, Screenshot[] images, BufferedText[] saved, Func<object, long> orderOf,
        RecordingEntry? recording, Task<SpeechFragment>? pending, bool isFinal, TranscriptTarget target,
        TranscriptTarget imageTarget, string question, string? imageInstruction, bool asked = false, bool recent = false)
        : base(Describe(images, saved, recording, asked), target.Provider, target.Model)
    {
        ProfileId = profileId;
        _images = images;
        _saved = saved;
        ArrivalOrder = images.Cast<object>().Concat(saved).OrderBy(orderOf).ToArray();
        _recording = recording;
        _target = target;
        _imageTarget = imageTarget;
        _question = question;
        _imageInstruction = imageInstruction;
        Asked = asked;
        Recent = recent;
        IsFinal = isFinal;
        Pending = pending;
        if (pending is null) Prepare(new(""));
        else
            // Observe a later recognition failure even if the user removes the queued request.
            _ = pending.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static AnalysisSource Describe(Screenshot[] images, BufferedText[] saved, RecordingEntry? entry, bool asked)
    {
        if (asked && images.Length + saved.Length == 0 && entry is null) return new AnalysisSource.Question();
        var records = saved.OfType<BufferedTranscript>().Select(t => t.Recording).DistinctBy(r => r.Stem).ToList();
        if (entry is not null && records.All(r => r.Stem != entry.Stem)) records.Add(entry);
        if (saved.All(t => t is BufferedTranscript))
        {
            if (records.Count == 0 && images.Length == 1) return new AnalysisSource.Screen(images[0]);
            if (records.Count == 1 && images.Length == 0) return new AnalysisSource.Transcript(records[0]);
        }
        return new AnalysisSource.Attachments(images.Length, records.AsReadOnly());
    }

    internal bool IncludesFinal(RecordingEntry entry) =>
        (IsFinal && _recording?.Stem == entry.Stem) || _saved.OfType<BufferedTranscript>().Any(t => t.IsFinal && t.Recording.Stem == entry.Stem);

    internal async Task<bool> ResolveMarkAsync(CancellationToken cancellation)
    {
        var fragment = await Pending!.WaitAsync(cancellation);
        cancellation.ThrowIfCancellationRequested();
        Pending = null;
        return Prepare(fragment);
    }

    private bool Prepare(SpeechFragment fragment)
    {
        var parts = _saved.Select(t => t.Text).ToList();
        if (!string.IsNullOrWhiteSpace(fragment.Text))
        {
            parts.Add(fragment.Text);
            if (_recording is not null) Fragment = new(_recording, fragment.Text, IsFinal, fragment.Interval);
        }
        else if (_recording is not null) Source = Describe(_images, _saved, null, Asked);
        _text = string.Join(Environment.NewLine + Environment.NewLine, parts);
        HasSpeech = parts.Count > _saved.Length || _saved.Any(t => t is BufferedTranscript);
        if (!HasSpeech)
        {
            // Copied and selected text belongs to the screenshot, even if a pending speech marker was silent.
            Provider = _imageTarget.Provider;
            Model = _imageTarget.Model;
        }
        if (_images.Length == 0 && HasSpeech && !Asked)
            _transcript = new TranscriptAnalysis(_text, _target, (Source as AnalysisSource.Transcript)?.Recording, fromProfile: false);
        return _images.Length > 0 || parts.Count > 0 || Asked;
    }

    public override FollowUpInput Input => _transcript is not null ? _transcript.Input with { Texts = TextCount } : new(_images,
        string.Join(Environment.NewLine + Environment.NewLine,
            new[] { _question, _text }.Where(s => !string.IsNullOrWhiteSpace(s))),
        HasSpeech && !Asked ? _target.Instruction : _imageInstruction, TextCount);

    /// <summary>The same selected text with the same question and model, sent on its own.</summary>
    internal bool SameSelection(BufferAnalysis other) =>
        _images.Length == 0 && other._images.Length == 0 && Pending is null && other.Pending is null &&
        _saved is [SelectedText mine] && other._saved is [SelectedText theirs] && mine == theirs &&
        _question == other._question && _imageInstruction == other._imageInstruction &&
        Provider == other.Provider && Model == other.Model && Length == other.Length;

    internal bool MaySplit => _transcript?.MaySplit == true;

    public override AnswerLength Length => HasSpeech ? _target.Length : _imageTarget.Length;

    public override Task<string> RunAsync(IAnalysisClient client, string key, string model, Action<string> report,
                                          AnswerStream? stream, CancellationToken cancellation)
    {
        if (_transcript is not null)
        {
            _transcript.History = History;
            return _transcript.RunAsync(client, key, model, report, stream, cancellation);
        }
        var input = Input;
        if (_images.Length == 0)
            return client.AnalyzeTextAsync(input.Question, input.SystemPrompt, model, key, cancellation, Options(stream));
        return client.AnalyzeImagesAsync(_images, input.Question, input.SystemPrompt,
            model, key, cancellation, Options(stream));
    }
}
