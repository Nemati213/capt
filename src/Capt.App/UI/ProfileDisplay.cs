using System.Windows.Threading;
using Capt.App.Audio;
using Capt.Core;

namespace Capt.App.UI;

/// <summary>One writer per surface. Only the full window follows the entire recording.</summary>
internal sealed class ProfileDisplay : IDisposable
{
    private readonly OutputRouter _router;
    private readonly RecordingSession _recording;
    private readonly ISettingsStore _settings;
    private readonly StealthAnswerLine _answerLine;
    private readonly IAnswerLineView _liveLine;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Queue<string> _lines = new();
    private readonly Queue<string> _phrases = new();
    private LiveTranscriptWindow? _window;
    internal LiveTranscriptWindow? Window => _window;
    private TextDestination _live, _answer;
    private DisplayAnswer? _selected;
    private bool _streaming;

    public ProfileDisplay(OutputRouter router, RecordingSession recording, ISettingsStore settings,
                          StealthAnswerLine answerLine, IAnswerLineView liveLine)
    {
        _router = router;
        _recording = recording;
        _settings = settings;
        _answerLine = answerLine;
        _liveLine = liveLine;
        router.Changed += Refresh;
        recording.TranscriptChanged += Phrase;
        _timer.Tick += NextLine;
        Refresh(false);
    }

    private void Refresh(bool replay)
    {
        var current = _router.VisibleAnswer;
        var liveChanged = _live != _router.Live;
        var answerChanged = replay || _answer != _router.Answer || !ReferenceEquals(_selected, current);
        if (!liveChanged && !answerChanged) return;
        var continues = _streaming && !replay && _router.Answer == _answer && current is not null;
        if (liveChanged) ClearLive();
        if (answerChanged && !continues) _answerLine.Dismiss();
        _live = _router.Live;
        _answer = _router.Answer;
        _selected = current;
        _streaming = _router.Streaming;
        if (_answer == TextDestination.Window && answerChanged)
        {
            if (continues && _window is { IsVisible: true })
                _window.SetContent(current, _router.Profile.AnswerOutput, keepScroll: true);
            else ShowWindow(current, _router.Profile.AnswerOutput);
        }
        else if (_live == TextDestination.Window && liveChanged)
            ShowWindow(null, _router.Profile.TranscriptOutput);
        else if (_answer != TextDestination.Window && _live != TextDestination.Window)
            _window?.Hide();

        if (answerChanged && current is not null && _answer is TextDestination.Overlay or TextDestination.CursorCard)
        {
            if (continues) _answerLine.Grow(current.Caption, finished: !_streaming);
            else if (!_answerLine.Open(current.Caption, _streaming, automatic: !replay)) _router.HideAnswer();
        }
        if (liveChanged) Phrase(null);
    }

    private void ShowWindow(DisplayAnswer? answer, TextOutputSettings style)
    {
        if (Platform.WindowPrivacy.Current is not { Enabled: true, Hidden: false }) return;
        if (_window is null)
        {
            _window = new LiveTranscriptWindow(_recording, _settings);
            // CaptWindow hides after Closing. Wait for that hide before restoring a shared transcript.
            _window.Closing += (_, _) =>
            {
                if (!CaptWindow.IsQuitting) _window.Dispatcher.BeginInvoke(_router.WindowClosed);
            };
        }
        _window.Display(answer, style);
    }

    private void ClearLive()
    {
        _timer.Stop();
        _liveLine.Hide();
        _lines.Clear();
        _phrases.Clear();
    }

    private void Phrase(string? phrase)
    {
        if (_live != TextDestination.Overlay) return;
        if (phrase is null)
        {
            ClearLive();
            var text = _recording.CurrentTranscript.TrimEnd();
            phrase = text[(text.LastIndexOf('\n') + 1)..];
        }
        if (string.IsNullOrWhiteSpace(phrase)) return;
        // Bound display latency without dropping anything from the recording or its transcript.
        while (_phrases.Count >= 3) _phrases.Dequeue();
        _phrases.Enqueue("Речь · " + phrase.Trim());
        NextPhrase();
    }

    private void NextPhrase()
    {
        if (_phrases.Count > 0 && _live == TextDestination.Overlay && !_timer.IsEnabled)
        {
            _timer.Start();
            NextLine(this, EventArgs.Empty);
        }
    }

    private void NextLine(object? sender, EventArgs e)
    {
        if (_lines.Count == 0 && _phrases.TryDequeue(out var phrase) && _liveLine.Prepare(phrase) is { } lines)
            foreach (var line in lines) _lines.Enqueue(line);
        if (_lines.TryDequeue(out var next))
            _liveLine.Show(next, _router.Profile.TranscriptOutput.Alpha());
        else
        {
            _liveLine.Hide();
            _timer.Stop();
        }
    }

    public void Dispose()
    {
        _router.Changed -= Refresh;
        _recording.TranscriptChanged -= Phrase;
        _timer.Tick -= NextLine;
        ClearLive();
        _answerLine.Dismiss();
        _window?.Close();
    }
}
