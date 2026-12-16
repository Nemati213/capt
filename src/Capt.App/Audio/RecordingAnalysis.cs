using System.ComponentModel;
using System.Windows.Threading;
using Capt.Core;

namespace Capt.App.Audio;

/// <summary>Holds completed recordings while a screenshot or another request owns the shared answer.</summary>
internal sealed class RecordingAnalysis : IDisposable
{
    private readonly CaptureSession _capture;
    private readonly RecordingSession _recording;
    private readonly Action _prepareAnswer;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Queue<RecordingTranscript> _waiting = new();
    private bool _disposed;

    public RecordingAnalysis(CaptureSession capture, RecordingSession recording, Action prepareAnswer)
    {
        _capture = capture;
        _recording = recording;
        _prepareAnswer = prepareAnswer;
        recording.AnalysisRequested += Enqueue;
        recording.RecordingRemoved += Remove;
        capture.PropertyChanged += OnCaptureChanged;
    }

    public Task CurrentRequest { get; private set; } = Task.CompletedTask;
    public int WaitingCount => _waiting.Count;
    public void CancelWaiting() => _waiting.Clear();
    public void CancelCurrent() => _capture.CancelTranscript();

    public Task SendCurrentAsync()
    {
        if (_disposed || !_recording.CanSend(_capture) || _recording.CurrentRecording is not { } entry)
            return Task.CompletedTask;
        var text = _recording.CurrentTranscript;
        _prepareAnswer();
        return _capture.IsStealthEnabled
            ? _capture.SendProfileTranscriptAsync(text, entry, _recording.RecordingTarget ?? _capture.ManualTarget)
            : _capture.SendTranscriptAsync(text, entry);
    }

    private void Enqueue(RecordingTranscript transcript)
    {
        _waiting.Enqueue(transcript);
        StartNext();
    }

    private void Remove(RecordingEntry entry)
    {
        var count = _waiting.Count;
        for (var i = 0; i < count; i++)
        {
            var job = _waiting.Dequeue();
            if (job.Entry.Stem != entry.Stem) _waiting.Enqueue(job);
        }
    }

    private void OnCaptureChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_waiting.Count == 0 || e.PropertyName is not (nameof(CaptureSession.IsIdle) or
            nameof(CaptureSession.IsUpdatingKey))) return;
        // Let the previous operation publish its final status before beginning another request.
        if (_capture.IsIdle && !_capture.IsUpdatingKey) _dispatcher.BeginInvoke(StartNext);
    }

    private void StartNext()
    {
        if (_disposed || !_capture.IsIdle || _capture.IsUpdatingKey || !_waiting.TryDequeue(out var job)) return;
        _prepareAnswer();
        CurrentRequest = _capture.SendProfileTranscriptAsync(job.Text, job.Entry, job.Target);
    }

    public void Dispose()
    {
        _disposed = true;
        _waiting.Clear();
        _capture.PropertyChanged -= OnCaptureChanged;
        _recording.AnalysisRequested -= Enqueue;
        _recording.RecordingRemoved -= Remove;
    }
}
