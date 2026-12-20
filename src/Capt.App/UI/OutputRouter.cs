using System.ComponentModel;
using Capt.App.Audio;
using Capt.Core;

namespace Capt.App.UI;

/// <summary>Only the two most recent texts are retained, never the JPEG or the request.</summary>
internal sealed record DisplayAnswer(string Label, string Text, string? Recording)
{
    public string Caption => $"{Label} · {Text}";
    private string[] Related { get; init; } = [];
    public bool Includes(string stem) => Recording == stem || Related.Contains(stem);

    public static DisplayAnswer From(AnalysisResult result) => result.Source switch
    {
        AnalysisSource.Transcript source => new("ИИ по записи", result.Text, source.Recording?.Stem),
        AnalysisSource.Attachments group => new("ИИ по вложениям", result.Text, group.Recordings.LastOrDefault()?.Stem)
            { Related = group.Recordings.Select(r => r.Stem).ToArray() },
        _ => new("ИИ по снимку", result.Text, null)
    };
}

/// <summary>Routes presentation only. No command here starts a recording or sends a request.</summary>
internal sealed class OutputRouter : IDisposable
{
    private readonly CaptureSession _capture;
    private readonly RecordingSession _recording;
    private readonly ISettingsStore _settings;
    private RecordingEntry? _entry;
    private TextDestination? _liveOverride;
    private bool _preferLive;
    private DisplayAnswer? _latest, _previous;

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
    public bool CanGoBack => _previous is not null;
    public bool OnPrevious => _previous is not null && ReferenceEquals(Selected, _previous);
    private TextDestination LiveTarget => CanShowLive ? _liveOverride ?? Profile.TranscriptOutput.Destination
                                                      : TextDestination.Hidden;
    private bool Shared => LiveTarget == Profile.AnswerOutput.Destination;
    public TextDestination Live => Shared && !_preferLive && Selected is not null
        ? TextDestination.Hidden : LiveTarget;
    public TextDestination Answer => Hidden || Selected is null || (Shared && _preferLive)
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
        if (_latest is null) return;
        if (switchAnswer && CanGoBack) Selected = OnPrevious ? _latest : _previous;
        _preferLive = false;
        Changed?.Invoke(true);
    }

    private void CaptureChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CaptureSession.IsStealthEnabled)) Reset();
        if (e.PropertyName != nameof(CaptureSession.StealthStatus) || !_capture.IsStealthEnabled ||
            _capture.StealthStatus != StealthStatus.Ready || _capture.Result is not { } result) return;
        _previous = _latest;
        Selected = _latest = DisplayAnswer.From(result);
        _preferLive = false;
        Changed?.Invoke(false);
    }

    private void Reset()
    {
        _previous = _latest = Selected = null;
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
        if (_previous?.Includes(entry.Stem) == true) _previous = null;
        if (_latest?.Includes(entry.Stem) == true) { _latest = _previous; _previous = null; }
        if (Selected?.Includes(entry.Stem) != true) return;
        Selected = _latest;
        Changed?.Invoke(false);
    }

    public void Dispose()
    {
        _capture.PropertyChanged -= CaptureChanged;
        _recording.Changed -= RecordingChanged;
        _recording.RecordingRemoved -= Remove;
    }
}
