using System.ComponentModel;
using Capt.App.Audio;
using Capt.Core;

namespace Capt.App.UI;

/// <summary>Only the texts of recent answers are retained, never the JPEG or the request.</summary>
internal sealed record DisplayAnswer(string Label, string Text, string? Recording)
{
    public string Caption => $"{Label} · {Text}";
    private string[] Related { get; init; } = [];
    public bool Includes(string stem) => Recording == stem || Related.Contains(stem);

    public static DisplayAnswer From(AnalysisResult result) => result.Source switch
    {
        AnalysisSource.Transcript source => new(LabelFor(source), result.Text, source.Recording?.Stem),
        AnalysisSource.Attachments group => new(LabelFor(group), result.Text, group.Recordings.LastOrDefault()?.Stem)
            { Related = group.Recordings.Select(r => r.Stem).ToArray() },
        _ => new(LabelFor(result.Source), result.Text, null)
    };

    public static string LabelFor(AnalysisSource? source) => source switch
    {
        AnalysisSource.Transcript => "ИИ по записи",
        AnalysisSource.Attachments => "ИИ по вложениям",
        AnalysisSource.Screen => "ИИ по снимку",
        _ => "ИИ"
    };
}

/// <summary>Routes presentation only. No command here starts a recording or sends a request.</summary>
internal sealed class OutputRouter : IDisposable
{
    private readonly CaptureSession _capture;
    private readonly RecordingSession _recording;
    private readonly ISettingsStore _settings;
    /// <summary>Answers of the current Stealth Mode session that keyboard navigation can return to.</summary>
    public const int MaxAnswers = 9;
    private readonly List<DisplayAnswer> _answers = [];
    private RecordingEntry? _entry;
    private TextDestination? _liveOverride;
    private bool _preferLive;
    private bool _answerHidden;
    private DisplayAnswer? Latest => _answers.Count > 0 ? _answers[^1] : null;

    public OutputRouter(CaptureSession capture, RecordingSession recording, ISettingsStore settings)
    {
        _capture = capture;
        _recording = recording;
        _settings = settings;
        capture.PropertyChanged += CaptureChanged;
        recording.Changed += RecordingChanged;
        recording.RecordingRemoved += Remove;
        Reset();
    }

    public event Action<bool>? Changed;
    /// <summary>Text of an answer still being generated, or null once it ends. Never added to the history.</summary>
    public event Action<string?>? StreamChanged;
    public const string StreamLabel = "ИИ · ответ формируется";

    /// <summary>Where a generated answer goes while it streams. The finished answer follows the usual rules.</summary>
    public TextDestination StreamTarget => Hidden || !_capture.IsStealthEnabled
        ? TextDestination.Hidden : Profile.AnswerOutput.Destination;

    /// <summary>The caption the finished answer will have, so a compact output can continue instead of restarting.</summary>
    public string StreamCaption(string text) => $"{DisplayAnswer.LabelFor(_capture.ActiveSource)} · {text.Trim()}";
    public bool Hidden { get; private set; }

    public void SetHidden(bool hidden)
    {
        if (Hidden == hidden) return;
        Hidden = hidden;
        Changed?.Invoke(false);
    }

    public StealthProfile Profile => _settings.Current.ActiveProfile;
    public bool CanShowLive => !Hidden && _capture.IsStealthEnabled && _entry is not null;
    public DisplayAnswer? Selected { get; private set; }
    public bool CanGoBack => _answers.Count > 1;
    public bool OnPrevious => CanGoBack && !ReferenceEquals(Selected, Latest);
    public int AnswerCount => _answers.Count;
    /// <summary>1-based position of the selected answer, oldest first, or 0 without answers.</summary>
    public int SelectedNumber => Selected is null ? 0 : _answers.IndexOf(Selected) + 1;
    public bool IsAnswerShown => Answer != TextDestination.Hidden;
    private TextDestination LiveTarget => CanShowLive ? _liveOverride ?? Profile.TranscriptOutput.Destination
                                                      : TextDestination.Hidden;
    private bool Shared => LiveTarget == Profile.AnswerOutput.Destination;
    public TextDestination Live => Shared && !_preferLive && Selected is not null
        ? TextDestination.Hidden : LiveTarget;
    public TextDestination Answer => Hidden || Selected is null || _answerHidden || (Shared && _preferLive)
        ? TextDestination.Hidden : Profile.AnswerOutput.Destination;

    public void SetDestination(bool live, TextDestination destination)
    {
        if (!_capture.IsStealthEnabled || !Enum.IsDefined(destination) ||
            (!live && destination == TextDestination.Hidden)) return;
        _settings.Update(s =>
        {
            var profile = s.ActiveProfile;
            (live ? profile.TranscriptOutput : profile.AnswerOutput).Destination = destination;
        });
        if (live) _liveOverride = null;
        else _answerHidden = false;
        _preferLive = live;
        Changed?.Invoke(!live);
    }

    /// <summary>Another profile is active: follow its destinations without replaying or resending anything.</summary>
    public void ProfileChanged()
    {
        _liveOverride = null;
        Changed?.Invoke(false);
    }

    public void ToggleLive()
    {
        if (!CanShowLive) return;
        _preferLive = Live == TextDestination.Hidden;
        _liveOverride = !_preferLive ? TextDestination.Hidden :
            Profile.TranscriptOutput.Destination == TextDestination.Hidden ? TextDestination.Window : null;
        Changed?.Invoke(false);
    }

    public void ResumeAfterTicker()
    {
        if (Shared && Answer == TextDestination.Taskbar && _recording.Phase == RecordingPhase.Recording)
            ToggleLive();
    }

    public void WindowClosed()
    {
        if (Live == TextDestination.Window) _liveOverride = TextDestination.Hidden;
    }

    public void ShowAnswer(bool switchAnswer = false)
    {
        if (Latest is null) return;
        if (switchAnswer && CanGoBack) Selected = OnPrevious ? Latest : _answers[^2];
        _preferLive = false;
        _answerHidden = false;
        Changed?.Invoke(true);
    }

    /// <summary>Takes the answer off its output until it is shown again. Phrases keep their place.</summary>
    public void HideAnswer()
    {
        if (!IsAnswerShown) return;
        _answerHidden = true;
        if (Shared) _preferLive = true;
        Changed?.Invoke(false);
    }

    /// <summary>Moves to an older (−1) or newer (+1) answer and shows it. Nothing is sent again.</summary>
    public bool Step(int delta)
    {
        if (Selected is null) return false;
        var index = _answers.IndexOf(Selected) + delta;
        if (index < 0 || index >= _answers.Count) return false;
        Selected = _answers[index];
        _preferLive = false;
        _answerHidden = false;
        Changed?.Invoke(true);
        return true;
    }

    private void CaptureChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CaptureSession.IsStealthEnabled)) Reset();
        if (e.PropertyName == nameof(CaptureSession.StreamingAnswer) && _capture.IsStealthEnabled)
            StreamChanged?.Invoke(_capture.StreamingAnswer);
        if (e.PropertyName != nameof(CaptureSession.StealthStatus) || !_capture.IsStealthEnabled ||
            _capture.StealthStatus != StealthStatus.Ready || _capture.Result is not { } result) return;
        Selected = DisplayAnswer.From(result);
        _answers.Add(Selected);
        if (_answers.Count > MaxAnswers) _answers.RemoveAt(0);
        _preferLive = false;
        _answerHidden = false;
        Changed?.Invoke(false);
    }

    private void Reset()
    {
        _answers.Clear();
        Selected = null;
        _answerHidden = false;
        _liveOverride = null;
        _entry = CurrentEntry;
        _preferLive = true;
        Changed?.Invoke(false);
    }

    private RecordingEntry? CurrentEntry => _capture.IsStealthEnabled && _recording.Phase != RecordingPhase.Starting
        ? _recording.CurrentRecording : null;

    private void RecordingChanged()
    {
        if (_entry == CurrentEntry) return;
        _entry = CurrentEntry;
        _liveOverride = null;
        _preferLive = true;
        Changed?.Invoke(false);
    }

    private void Remove(RecordingEntry entry)
    {
        _answers.RemoveAll(answer => answer.Includes(entry.Stem));
        if (Selected?.Includes(entry.Stem) != true) return;
        Selected = Latest;
        Changed?.Invoke(false);
    }

    public void Dispose()
    {
        _capture.PropertyChanged -= CaptureChanged;
        _recording.Changed -= RecordingChanged;
        _recording.RecordingRemoved -= Remove;
    }
}
