using System.Diagnostics;
using System.Text;

namespace Capt.Core;

/// <summary>Preferred answer size. Stored as a number in settings, so Normal stays zero.</summary>
public enum AnswerLength { Normal, Short, Long }

/// <summary>How a received answer ended. Anything but Complete is shown with a marker.</summary>
public enum AnswerEnd { Complete, Truncated, Interrupted, Stopped }

public static class AnswerLengthExtensions
{
    public static int MaxTokens(this AnswerLength length) => length switch
    {
        AnswerLength.Short => 600,
        AnswerLength.Long => 4000,
        _ => 1200
    };

    /// <summary>A token cap alone cuts answers mid-sentence. Ask the model for a short answer as well.</summary>
    internal static string? Hint(this AnswerLength length) =>
        length == AnswerLength.Short ? "Отвечай кратко: не больше нескольких предложений." : null;

    public static string Title(this AnswerLength length) => length switch
    {
        AnswerLength.Short => "Короткий",
        AnswerLength.Long => "Подробный",
        _ => "Обычный"
    };
}

/// <summary>Per-call parameters of a final answer. Intermediate notes use <see cref="Notes"/>.</summary>
public sealed record AnswerOptions(AnswerLength Length = AnswerLength.Normal, AnswerStream? Stream = null)
{
    public static readonly AnswerOptions Notes = new();
    internal FollowUpTurn? FollowUp { get; init; }
    internal IReadOnlyList<DialogTurn> History { get; init; } = [];
}

/// <summary>
/// Text of one answer while the provider generates it. Appends come from a worker thread.
/// Holds only answer text, never the request, attachments or the key.
/// </summary>
public sealed class AnswerStream(Action? changed = null)
{
    private readonly object _gate = new();
    private readonly StringBuilder _text = new();
    private readonly long _started = Stopwatch.GetTimestamp();
    private TimeSpan? _firstChunk;
    private bool _truncated;

    public string Text { get { lock (_gate) return _text.ToString(); } }
    public bool HasText { get { lock (_gate) return _text.Length > 0; } }
    /// <summary>Time from the start of the request to the first non-empty fragment.</summary>
    public TimeSpan? FirstChunk { get { lock (_gate) return _firstChunk; } }
    /// <summary>The provider stopped at the token limit.</summary>
    public bool Truncated { get { lock (_gate) return _truncated; } }

    public void Append(string fragment)
    {
        if (fragment.Length == 0) return;
        lock (_gate)
        {
            _firstChunk ??= Stopwatch.GetElapsedTime(_started);
            _text.Append(fragment);
        }
        changed?.Invoke();
    }

    public void MarkTruncated()
    {
        lock (_gate) _truncated = true;
    }
}
