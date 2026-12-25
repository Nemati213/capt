namespace Capt.Core;

/// <summary>One earlier question and its answer, as text. Screenshots are never kept for the dialog.</summary>
internal sealed record DialogTurn(string Question, string Answer);

/// <summary>The memory a request belongs to. A later reset or another profile makes it stale.</summary>
internal readonly record struct DialogScope(Guid Profile, long Number);

// Off by default. The dialog lives in memory only and goes along with every manual or automatic request of its profile,
// except the analysis of a saved recording.
public sealed partial class CaptureSession
{
    // Long questions are transcripts or pasted text, long answers are explanations. The beginning carries the topic.
    internal const int MemoryQuestionLength = 4_000, MemoryAnswerLength = 8_000, MemoryTotalLength = 24_000;

    private sealed record Remembered(ApiProvider Provider, DialogTurn Turn, IReadOnlyList<RecordingEntry> Recordings);
    private readonly List<Remembered> _memory = [];
    private long _memoryScope;

    private DialogScope? CurrentMemory => _settings.Current.ActiveProfile is { MemoryTurns: > 0 } profile
        ? new(profile.Id, _memoryScope) : null;

    public bool KeepsDialog => CurrentMemory is not null;
    public bool HasMemory => _memory.Count > 0;

    /// <summary>How many earlier messages the next request takes along, or null when there are none.</summary>
    public string? MemoryLabel
    {
        get
        {
            // Text seen by one provider never goes to the other one.
            var counts = _memory.Select(item => item.Provider).Distinct()
                .Select(provider => (Provider: provider, Count: MemoryFor(provider).Count * 2)).Where(c => c.Count > 0).ToArray();
            return counts switch
            {
                [] => null,
                [var (_, count)] => $"Память: {count} {(count is 2 or 4 ? "сообщения" : "сообщений")}",
                _ => "Память: " + string.Join(", ", counts.Select(c => $"{c.Provider} {c.Count}"))
            };
        }
    }

    /// <summary>What the next request can take along: the buffer and the memory of the dialog.</summary>
    public string ContextLabel => MemoryLabel is { } memory ? $"{BufferLabel} · {memory}" : BufferLabel;

    private IReadOnlyList<DialogTurn> MemoryFor(ApiProvider provider)
    {
        var turns = new List<DialogTurn>();
        var length = 0;
        foreach (var (_, turn, _) in _memory.Where(item => item.Provider == provider).Reverse()
                     .Take(_settings.Current.ActiveProfile.MemoryTurns))
        {
            length += turn.Question.Length + turn.Answer.Length;
            if (length > MemoryTotalLength) break;
            turns.Insert(0, turn);
        }
        return turns;
    }

    private void RememberTurn(AnalysisRequest job, string answer)
    {
        if (_stopping || job.Memory is not { } scope || scope != CurrentMemory || string.IsNullOrWhiteSpace(answer)) return;
        var question = job.MemoryQuestion;
        if (job is not FollowUpAnalysis && job.Input.Images.Count is > 0 and var images)
            question = $"{question}\n[К вопросу прилагались снимки: {images}. Сейчас их нет.]".TrimStart();
        if (string.IsNullOrWhiteSpace(question)) return;
        _memory.Add(new(job.Provider, new(Shorten(question, MemoryQuestionLength), Shorten(answer, MemoryAnswerLength)),
            Recordings(job.Source)));
        if (_memory.Count > StealthProfile.MemoryChoices.Max() * 2) _memory.RemoveAt(0);
        RaiseMemory();
    }

    private static string Shorten(string text, int length)
    {
        const string Note = "\n[Дальше сокращено.]";
        if (text.Length <= length) return text;
        length -= Note.Length;
        if (char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length] + Note;
    }

    /// <summary>Starts a new dialog. A request that is still running will not be remembered.</summary>
    public void ForgetDialog() => ForgetTurns(_ => true);

    private void ForgetTurns(Predicate<Remembered> match)
    {
        if (_memory.RemoveAll(match) == 0 && _active is null && !HasWaiting && _retry?.History is not { Count: > 0 }) return;
        _memoryScope++;
        // A retry must not bring back what the user has just removed.
        if (_retry is { } retry) retry.History = [];
        RaiseMemory();
    }

    private void RaiseMemory()
    {
        Raise(nameof(HasMemory));
        Raise(nameof(MemoryLabel));
        Raise(nameof(ContextLabel));
    }
}
