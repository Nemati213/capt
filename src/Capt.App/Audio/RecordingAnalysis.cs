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
        var text = _recording.CurrentTranscript;
        _prepareAnswer();
        return CurrentRequest = _capture.IsStealthEnabled
            ? _capture.SendProfileTranscriptAsync(text, entry, _recording.RecordingTarget ?? _capture.ManualTarget)
            : _capture.SendTranscriptAsync(text, entry);
    }

    private void Enqueue(RecordingTranscript transcript)
    {
        if (!_disposed)
            CurrentRequest = _capture.SendFinalTranscriptAsync(transcript.Text, transcript.Entry,
                transcript.Target, _prepareAnswer);
    }

    public void Dispose()
    {
        _disposed = true;
        _capture.CancelWaiting();
        _recording.AnalysisRequested -= Enqueue;
        _recording.RecordingRemoved -= _capture.RecordingRemoved;
    }
}
