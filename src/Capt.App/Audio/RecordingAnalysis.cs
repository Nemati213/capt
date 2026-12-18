using Capt.Core;

namespace Capt.App.Audio;

/// <summary>Submits recording snapshots to the same queue as screenshots and history entries.</summary>
internal sealed class RecordingAnalysis : IDisposable
{
    private readonly CaptureSession _capture;
    private readonly RecordingSession _recording;
    private readonly Action _prepareAnswer;
    private bool _disposed;

    public RecordingAnalysis(CaptureSession capture, RecordingSession recording, Action prepareAnswer)
    {
        _capture = capture;
        _recording = recording;
        _prepareAnswer = prepareAnswer;
        recording.AnalysisRequested += Enqueue;
        recording.TranscriptBuffered += capture.BufferTranscript;
        recording.RecordingRemoved += capture.RecordingRemoved;
    }

    public Task CurrentRequest { get; private set; } = Task.CompletedTask;
    public int WaitingCount => _capture.WaitingCount;
    public void CancelWaiting() => _capture.CancelWaiting();
    public void CancelCurrent() => _capture.CancelAnalysis();

    public Task RetryAsync()
    {
        if (_disposed || !_capture.CanRetryAnalysis) return Task.CompletedTask;
        _prepareAnswer();
        return CurrentRequest = _capture.RetryAnalysisAsync();
    }

    public Task SendCurrentAsync()
    {
        if (_disposed || !_recording.CanSend(_capture) || _recording.CurrentRecording is not { } entry)
            return Task.CompletedTask;
        var profile = _capture.IsStealthEnabled ? _recording.ProfileTarget : null;
        var target = profile ?? _capture.ManualTarget;
        if (_recording.IsFinishing)
        {
            // Freeze the destination now. StopAsync owns the final text, including callbacks still in flight.
            _recording.RequestAfterStop(target, profile is not null);
            return Task.CompletedTask;
        }
        var text = _recording.CurrentTranscript;
        if (_recording.Phase == RecordingPhase.Idle)
            return CurrentRequest = _capture.SendFinalTranscriptAsync(text, entry, target, _prepareAnswer, profile is not null);
        _prepareAnswer();
        return CurrentRequest = profile is not null
            ? _capture.SendProfileTranscriptAsync(text, entry, profile)
            : _capture.SendTranscriptAsync(text, entry);
    }

    private void Enqueue(RecordingTranscript transcript)
    {
        if (!_disposed)
            CurrentRequest = _capture.SendFinalTranscriptAsync(transcript.Text, transcript.Entry,
                transcript.Target, _prepareAnswer, transcript.FromProfile);
    }

    public void Dispose()
    {
        _disposed = true;
        _capture.CancelWaiting();
        _recording.AnalysisRequested -= Enqueue;
        _recording.TranscriptBuffered -= _capture.BufferTranscript;
        _recording.RecordingRemoved -= _capture.RecordingRemoved;
    }
}
