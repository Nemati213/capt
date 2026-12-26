using System.ComponentModel;
using Capt.App.Audio;
using Capt.Core;

namespace Capt.App.UI;

/// <summary>Only the texts of recent answers are retained, never the JPEG or the request.</summary>
/// <param name="Text">The original answer, for copying.</param>
internal sealed record DisplayAnswer(string Label, string Text, string? Recording, bool Growing = false)
{
    /// <summary>The answer without Markdown and LaTeX, for reading.</summary>
    public string Shown { get; } = PlainAnswer.From(Text, Growing);
    public string Caption => $"{Label} · {Shown}";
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
        AnalysisSource.Question => "ИИ на вопрос",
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
    private readonly System.Windows.Threading.DispatcherTimer _timeout = new();
    private bool _show;
    private bool _suppress; // User hid this request or was already reading when it began.
    private Guid? _copyProfile;
    private long _deadline;
    private DisplayAnswer? _stream;
    private DisplayAnswer? Latest => _answers.Count > 0 ? _answers[^1] : null;
    public DisplayAnswer? VisibleAnswer => IsAnswerShown ? _stream ?? Selected : null;
    public bool Streaming => _stream is not null;
    public event Action<string>? CopyRequested;

    public OutputRouter(CaptureSession capture, RecordingSession recording, ISettingsStore settings)
    {
        _capture = capture;
        _recording = recording;
        _settings = settings;
        capture.PropertyChanged += CaptureChanged;
        recording.Changed += RecordingChanged;
        recording.RecordingRemoved += Remove;
        _timeout.Tick += (_, _) => HideAnswer();
        Reset();
    }

    public event Action<bool>? Changed;

    public bool Hidden { get; private set; }
    public bool Blocked => Hidden || !_settings.Current.EnableCaptureProtection;
    public StealthProfile Profile => _settings.Current.ActiveProfile;
    public bool CanShowLive => !Blocked && _capture.IsStealthEnabled && _entry is not null;
    public DisplayAnswer? Selected { get; private set; }
    public bool CanGoBack => _answers.Count > 1;
    public bool OnPrevious => CanGoBack && !ReferenceEquals(Selected, Latest);
    public int AnswerCount => _answers.Count;
    public int SelectedNumber => Selected is null ? 0 : _answers.FindIndex(a => ReferenceEquals(a, Selected)) + 1;
    public bool IsAnswerShown => !Blocked && _show;
    public TextDestination Answer => IsAnswerShown ? Profile.AnswerOutput.Destination : TextDestination.Hidden;
    private TextDestination LiveTarget => CanShowLive ? _liveOverride ?? Profile.TranscriptOutput.Destination
                                                      : TextDestination.Hidden;
    public TextDestination Live => LiveTarget == Answer ? TextDestination.Hidden : LiveTarget;
    public static TextDestination[] Targets(bool live) => live
        ? [TextDestination.Hidden, TextDestination.Window, TextDestination.Overlay]
        : [TextDestination.Window, TextDestination.Overlay, TextDestination.CursorCard];

    public void SetHidden(bool hidden)
    {
        Hidden = hidden;
        if (Blocked) ClearPresentation();
        if (hidden) _copyProfile = null;
        Changed?.Invoke(false);
    }

    public void SetDestination(bool live, TextDestination destination)
    {
        if (!_capture.IsStealthEnabled || !Targets(live).Contains(destination)) return;
        _settings.Update(s =>
        {
            var profile = s.ActiveProfile;
            (live ? profile.TranscriptOutput : profile.AnswerOutput).Destination = destination;
        });
        if (live) _liveOverride = null;
        Changed?.Invoke(false);
    }

    public void ProfileChanged()
    {
        _liveOverride = null;
        _copyProfile = null;
        ClearPresentation();
        Changed?.Invoke(false);
    }

    public void ToggleLive()
    {
        if (!CanShowLive) return;
        if (Live != TextDestination.Hidden) _liveOverride = TextDestination.Hidden;
        else
        {
            _liveOverride = Profile.TranscriptOutput.Destination == TextDestination.Hidden ? TextDestination.Window : null;
            if (LiveTarget == Answer) ClearPresentation();
        }
        Changed?.Invoke(false);
    }

    public void WindowClosed()
    {
        if (Answer == TextDestination.Window) HideAnswer();
        else if (Live == TextDestination.Window)
        {
            _liveOverride = TextDestination.Hidden;
            Changed?.Invoke(false);
        }
    }

    public void ShowAnswer(bool switchAnswer = false, int? seconds = null)
    {
        if (Blocked || Latest is null) return;
        if (switchAnswer && CanGoBack) Selected = OnPrevious ? Latest : _answers[^2];
        ClearPresentation();
        _show = true;
        if (seconds.HasValue) StartTimer(seconds.Value);
        Changed?.Invoke(true);
    }

    private void StartTimer(int seconds)
    {
        _deadline = Environment.TickCount64 + seconds * 1000L;
        _timeout.Interval = TimeSpan.FromSeconds(seconds);
        _timeout.Start();
    }

    public void Extend()
    {
        if (!_timeout.IsEnabled) return;
        _deadline += (long)StealthAnswerLine.PinExtension.TotalMilliseconds;
        _timeout.Interval = TimeSpan.FromMilliseconds(Math.Max(1, _deadline - Environment.TickCount64));
    }

    private void ClearPresentation()
    {
        _timeout.Stop();
        _show = false;
        _stream = null;
        if (_capture.StealthStatus == StealthStatus.Sending) _suppress = true;
    }

    public void HideAnswer()
    {
        ClearPresentation();
        Changed?.Invoke(false);
    }

    public bool Step(int delta)
    {
        var index = SelectedNumber - 1 + delta;
        if (Blocked || Selected is null || index < 0 || index >= _answers.Count) return false;
        Selected = _answers[index];
        ShowAnswer();
        return true;
    }

    private void CaptureChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CaptureSession.IsStealthEnabled)) Reset();
        if (!_capture.IsStealthEnabled) return;
        if (e.PropertyName == nameof(CaptureSession.StreamingAnswer) &&
            _capture.StreamingAnswer is { } text && Profile.ShowAnswers == AnswerVisibility.Streaming &&
            !Blocked && !_suppress && (!_show || Streaming))
        {
            _stream = new(DisplayAnswer.LabelFor(_capture.ActiveSource), text.Trim(), null, Growing: true);
            _show = true;
            Changed?.Invoke(false);
        }
        if (e.PropertyName != nameof(CaptureSession.StealthStatus)) return;
        if (_capture.StealthStatus == StealthStatus.Sending)
        {
            _suppress = Blocked || _show;
            _copyProfile = !Hidden && Profile.CopyAnswers ? Profile.Id : null;
            return;
        }
        if (_capture.StealthStatus != StealthStatus.Ready || _capture.Result is not { } result)
        {
            if (Streaming) HideAnswer();
            return;
        }

        var incoming = DisplayAnswer.From(result);
        var reading = _show && !Streaming;
        _stream = null;
        _answers.Add(incoming);
        // Keep the open answer even when a long burst fills the history.
        if (_answers.Count > MaxAnswers)
            _answers.RemoveAt(reading && ReferenceEquals(Selected, _answers[0]) ? 1 : 0);
        if (!reading)
        {
            Selected = incoming;
            _show = !Blocked && !_suppress && Profile.ShowAnswers != AnswerVisibility.Manual;
            if (_show && Profile.ShowAnswers == AnswerVisibility.Timed)
                StartTimer(Profile.AnswerSeconds);
        }
        Changed?.Invoke(false);
        if (!Hidden && !result.IsPartial && Profile.CopyAnswers && _copyProfile == Profile.Id &&
            _capture.ActiveCopyProfile == Profile.Id)
            CopyRequested?.Invoke(result.Text);
        _copyProfile = null;
    }

    private void Reset()
    {
        _answers.Clear();
        Selected = null;
        _copyProfile = null;
        ClearPresentation();
        _liveOverride = null;
        _entry = CurrentEntry;
        Changed?.Invoke(false);
    }

    private RecordingEntry? CurrentEntry => _capture.IsStealthEnabled && _recording.Phase != RecordingPhase.Starting
        ? _recording.CurrentRecording : null;

    private void RecordingChanged()
    {
        if (_entry == CurrentEntry) return;
        _entry = CurrentEntry;
        _liveOverride = null;
        Changed?.Invoke(false);
    }

    private void Remove(RecordingEntry entry)
    {
        _answers.RemoveAll(answer => answer.Includes(entry.Stem));
        if (Selected?.Includes(entry.Stem) != true) return;
        Selected = Latest;
        if (!Streaming) ClearPresentation();
        Changed?.Invoke(false);
    }

    public void Dispose()
    {
        _timeout.Stop();
        _capture.PropertyChanged -= CaptureChanged;
        _recording.Changed -= RecordingChanged;
        _recording.RecordingRemoved -= Remove;
    }
}
