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
    private readonly StatusButton _button;
    private readonly StealthAnswerLine _answerLine;
    private readonly IAnswerLineView _liveLine;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Queue<string> _lines = new();
    private readonly Queue<string> _phrases = new();
    private LiveTranscriptWindow? _window;
    private TextDestination _live, _answer;
    private DisplayAnswer? _selected;
    private bool _streaming;

    public ProfileDisplay(OutputRouter router, RecordingSession recording, ISettingsStore settings,
                          StatusButton button, StealthAnswerLine answerLine, IAnswerLineView liveLine)
    {
        _router = router;
        _recording = recording;
        _settings = settings;
        _button = button;
        _answerLine = answerLine;
        _liveLine = liveLine;
        router.Changed += Refresh;
        router.StreamChanged += Stream;
        recording.TranscriptChanged += Phrase;
        button.PassFinished += PassFinished;
        button.NoticeFinished += NextPhrase;
        _timer.Tick += NextLine;
        Refresh(false);
    }

    private void Refresh(bool replay)
    {
        _button.SetHidden(_router.Hidden);
        if (_router.Hidden)
        {
            _answerLine.Dismiss();
            ClearLive();
            _window?.Hide();
            _live = _answer = TextDestination.Hidden;
            _selected = null;
            return;
        }
        var liveChanged = _live != _router.Live ||
                          (_router.Live == TextDestination.Window && _window?.IsVisible != true);
        var answerChanged = replay || _answer != _router.Answer || !ReferenceEquals(_selected, _router.Selected);
        if (!liveChanged && !answerChanged) return;
        if (liveChanged) ClearLive();
        if (answerChanged && _answer == TextDestination.Overlay) _answerLine.Dismiss();
        if (answerChanged && _answer == TextDestination.Taskbar &&
            (_router.Answer != TextDestination.Taskbar || replay)) _button.Clear();

        _live = _router.Live;
        _answer = _router.Answer;
        _selected = _router.Selected;
        _button.SelectAnswer(_selected?.Caption);
        if (_answer == TextDestination.Window && answerChanged)
            ShowWindow(_selected, _router.Profile.AnswerOutput);
        else if (_live == TextDestination.Window && liveChanged)
            ShowWindow(null, _router.Profile.TranscriptOutput);
        else if (_answer != TextDestination.Window && _live != TextDestination.Window)
            _window?.Hide();

        if (answerChanged && _selected is { } answer)
        {
            if (_answer == TextDestination.Overlay)
                _answerLine.Play(answer.Caption);
            // A new taskbar answer already has the usual delayed pass scheduled by StatusButton.
            if (_answer == TextDestination.Taskbar && (replay || !_button.IsAutoStartPending))
                _button.ShowText(answer.Caption, live: false);
        }
        if (liveChanged) Phrase(null);
    }

    /// <summary>
    /// Shows a growing answer in the window. The finished answer then replaces it through Refresh,
    /// because the router selects a new answer.
    /// </summary>
    private void Stream(string? text)
    {
        if (text is null || _router.StreamTarget != TextDestination.Window)
        {
            _streaming = false;
            return;
        }
        // The user closed the window during this answer. Show the finished answer as usual.
        if (_streaming && _window is { IsVisible: false }) return;
        var answer = new DisplayAnswer(OutputRouter.StreamLabel, text, null);
        if (_streaming && _window is { IsVisible: true }) _window.SetContent(answer, _router.Profile.AnswerOutput, keepScroll: true);
        else
        {
            if (_live == TextDestination.Window) ClearLive();
            ShowWindow(answer, _router.Profile.AnswerOutput);
            // The window no longer shows the transcript, so a later Refresh must place the right content.
            if (_live == TextDestination.Window) _live = TextDestination.Hidden;
            _answer = TextDestination.Window;
            _selected = answer;
        }
        _streaming = true;
    }

    private void ShowWindow(DisplayAnswer? answer, TextOutputSettings style)
    {
        if (_window is null)
        {
            _window = new LiveTranscriptWindow(_recording, _settings);
            _window.Closing += (_, _) => _router.WindowClosed();
        }
        _window.Display(answer, style);
    }

    private void ClearLive()
    {
        _timer.Stop();
        _liveLine.Hide();
        _lines.Clear();
        _phrases.Clear();
        if (_button.IsLive) _button.Clear();
    }

    private void Phrase(string? phrase)
    {
        if (_live is not (TextDestination.Overlay or TextDestination.Taskbar)) return;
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

    private void PassFinished()
    {
        if (_answer == TextDestination.Taskbar) _router.ResumeAfterTicker();
        NextPhrase();
    }

    private void NextPhrase()
    {
        if (_phrases.Count == 0) return;
        if (_live == TextDestination.Taskbar)
        {
            if (_button.ScrollingText is null) _button.ShowText(_phrases.Dequeue(), live: true);
        }
        else if (_live == TextDestination.Overlay && !_timer.IsEnabled)
        {
            _timer.Start();
            NextLine(this, EventArgs.Empty);
        }
    }

    private void NextLine(object? sender, EventArgs e)
    {
        if (_answerLine.IsVisible) { _liveLine.Hide(); return; }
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
        _router.StreamChanged -= Stream;
        _recording.TranscriptChanged -= Phrase;
        _button.PassFinished -= PassFinished;
        _button.NoticeFinished -= NextPhrase;
        _timer.Tick -= NextLine;
        ClearLive();
        _window?.Close();
    }
}
