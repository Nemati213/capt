using System.Windows.Threading;
using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.UI;

/// <summary>
/// Typing a question without a window. The keyboard is taken only while the typed text is on screen, and every end
/// other than <see cref="Finish"/> drops the text without sending it.
/// </summary>
internal sealed class QuestionTyping : IDisposable
{
    internal static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(60);
    internal const string NoRights = "Ввод не включён: активная программа запущена с повышенными правами, и Windows не передаёт Capt её нажатия.";
    internal const string NoHook = "Ввод не включён: Windows не разрешила принимать нажатия. Повторите команду.";
    internal const string Cancelled = "Ввод отменён. Ничего не отправлено";
    internal const string Idle = "Ввод выключен: минуту не было нажатий. Вопрос не отправлен.";
    internal const string Lost = "Ввод выключен: набранный текст нельзя показать. Вопрос не отправлен.";
    internal const string OwnWindowNotice = "Пауза: активно окно Capt";
    internal const string HigherRightsNotice = "Пауза: программа с повышенными правами, нажатия получает она";

    private readonly ITypingKeyboard _keyboard;
    private readonly ITypedQuestionView _view;
    private readonly Func<long> _clock;
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private QuestionDraft _draft = new();
    private TypingPause _pause;
    private long _lastKey, _nextPauseCheck;

    public QuestionTyping(ITypingKeyboard keyboard, ITypedQuestionView view, Func<long>? clock = null)
    {
        _keyboard = keyboard;
        _view = view;
        _clock = clock ?? (() => Environment.TickCount64);
        _watch.Tick += (_, _) => Watch();
    }

    public bool IsActive { get; private set; }

    /// <summary>The typing ended by itself or with Esc. The message never contains the typed text.</summary>
    public event Action<string, bool>? Ended;

    /// <summary>A region selection needs Esc and the arrows for itself.</summary>
    public bool Suspended { set => _keyboard.Suspended = value; }

    private string? _status;
    /// <summary>Shown above the question while the user speaks a part of it. Ignored when nothing is being typed.</summary>
    public string? Status
    {
        set
        {
            if (!IsActive || _status == value) return;
            _status = value;
            _lastKey = _clock();
            Refresh();
        }
    }

    /// <summary>Adds spoken text to the question, separated from the words before it.</summary>
    public void Insert(string text)
    {
        if (!IsActive) return;
        var before = _draft.Text;
        Receive(new(TypedEdit.Text, before.Length > 0 && !char.IsWhiteSpace(before[^1]) ? " " + text : text));
    }

    /// <summary>Starts the typing or returns the reason why it did not start.</summary>
    public string? Start()
    {
        if (IsActive) return null;
        if (_keyboard.Pause == TypingPause.HigherRights) return NoRights;
        _draft = new();
        _pause = TypingPause.None;
        _status = null;
        // Show first: keys must never be taken while the user cannot see it.
        if (_view.Show("", null) is { } problem) return Abandon(problem);
        if (!_keyboard.Start(Receive)) return Abandon(NoHook);
        IsActive = true;
        _lastKey = _clock();
        _nextPauseCheck = 0;
        _watch.Start();
        return null;
    }

    private string Abandon(string problem)
    {
        _view.Hide();
        return problem;
    }

    /// <summary>Ends the typing and hands over the question, or null when nothing was typed.</summary>
    public string? Finish()
    {
        var question = IsActive && !_draft.IsEmpty ? _draft.Text : null;
        Cancel();
        return question;
    }

    /// <summary>Ends the typing and drops the text.</summary>
    public void Cancel()
    {
        if (!IsActive) return;
        IsActive = false;
        _watch.Stop();
        _keyboard.Stop();
        _view.Hide();
        _draft = new();
    }

    private void End(string reason, bool error)
    {
        Cancel();
        Ended?.Invoke(reason, error);
    }

    private void Receive(TypedInput input)
    {
        if (!IsActive) return;
        _lastKey = _clock();
        switch (input.Edit)
        {
            case TypedEdit.Cancel: End(Cancelled, error: false); return;
            case TypedEdit.Text: _draft.Add(input.Text); break;
            case TypedEdit.NewLine: _draft.NewLine(); break;
            case TypedEdit.Erase: _draft.Erase(); break;
            case TypedEdit.EraseWord: _draft.EraseWord(); break;
        }
        Refresh();
    }

    private void Refresh()
    {
        if (_view.Show(_draft.Text, _pause switch
            {
                TypingPause.OwnWindow => OwnWindowNotice,
                TypingPause.HigherRights => HigherRightsNotice,
                _ => _status
            }) is not null) End(Lost, error: true);
    }

    internal void Watch()
    {
        if (!IsActive) return;
        var now = _clock();
        // Speaking can take as long as the limit itself.
        if (_status is null && now - _lastKey >= IdleLimit.TotalMilliseconds) { End(Idle, error: !_draft.IsEmpty); return; }
        if (!_view.Follow()) { End(Lost, error: true); return; }
        if (now < _nextPauseCheck) return;
        _nextPauseCheck = now + 200;
        var pause = _keyboard.Pause;
        if (pause == _pause) return;
        _pause = pause;
        Refresh();
    }

    public void Dispose()
    {
        Cancel();
        _keyboard.Dispose();
        _view.Dispose();
    }
}
