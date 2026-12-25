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
        capture.FinalDiscarded += recording.ExcludeFinal;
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

    public bool CanRetryWithFallback => !_disposed && _capture.CanRetryWithFallback;

    public Task RetryWithFallbackAsync(Func<FallbackOffer, bool> confirm)
    {
        if (!CanRetryWithFallback) return Task.CompletedTask;
        return CurrentRequest = _capture.RetryWithFallbackAsync(
            offer => confirm(offer) && !_disposed, _prepareAnswer);
    }

    public Task SendCurrentAsync()
    {
        if (_disposed || !_recording.CanSend(_capture))
            return Task.CompletedTask;
        var profile = _capture.IsStealthEnabled ? _recording.ProfileTarget : null;
        var target = CurrentTarget;
        if (!_recording.CanSendRecording(_capture) || _recording.CurrentRecording is not { } entry)
            return CurrentRequest = _capture.FlushAsync(target, _prepareAnswer);
        if (_recording.IsFinishing)
        {
            // Reserve the queue slot and detach the current images now, before refinement completes.
            var pending = _recording.RequestAfterStop(target, profile is not null);
            CurrentRequest = _capture.FlushAsync(target, _prepareAnswer, entry, pending, final: true);
            return Task.CompletedTask;
        }
        if (_recording.Phase == RecordingPhase.Idle)
        {
            if (_capture.HasAttachments)
                return CurrentRequest = _capture.FlushAsync(target, _prepareAnswer);
            // A failed automatic send may have left the saved recording outside the manual buffer.
            return CurrentRequest = _capture.FlushAsync(target, _prepareAnswer, entry,
                Task.FromResult(_recording.RemainingFragment), final: true);
        }
        return CurrentRequest = _capture.FlushAsync(target, _prepareAnswer, entry, _recording.MarkTranscriptAsync());
    }

    /// <summary>Sends a typed question with the buffer. A running recording and its mark are left alone.</summary>
    public Task AskAsync(string question, Action prepareAnswer)
    {
        if (_disposed) return Task.CompletedTask;
        return CurrentRequest = _capture.AskAsync(question, CurrentTarget, prepareAnswer);
    }

    private TranscriptTarget CurrentTarget =>
        (_capture.IsStealthEnabled ? _recording.ProfileTarget : null) ?? _capture.ManualTarget;

    /// <summary>Sends the last minutes of the running recording with the buffer and, if typed, a question.</summary>
    public Task SendRecentAsync(string? question, Action prepareAnswer)
    {
        if (_disposed || !_recording.CanSendRecent(_capture) || _recording.CurrentRecording is not { } entry ||
            (question is null && _capture.IsSendingRecent)) return Task.CompletedTask;
        return CurrentRequest = _capture.SendRecentAsync(CurrentTarget, entry,
            _recording.RecentTranscriptAsync(_capture.RecentSeconds), question, prepareAnswer);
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
        _capture.FinalDiscarded -= _recording.ExcludeFinal;
        _recording.RecordingRemoved -= _capture.RecordingRemoved;
    }
}
