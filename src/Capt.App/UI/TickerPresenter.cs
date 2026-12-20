using System.ComponentModel;
using Capt.Core;

namespace Capt.App.UI;

/// <summary>
/// Opens the ticker window from the answer views outside Stealth Mode. In Stealth Mode the answer scrolls
/// through the Capt button instead (StatusButton), which also starts the automatic pass.
/// </summary>
internal sealed class TickerPresenter : IDisposable
{
    private readonly CaptureSession _session;
    private string? _answer;
    internal TickerWindow? Window { get; private set; }

    public TickerPresenter(CaptureSession session)
    {
        _session = session;
        _session.PropertyChanged += OnSessionChanged;
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(CaptureSession.ResultText)) return;
        var answer = _session.IsIdle && _session.ErrorMessage is null ? _session.Answer : null;
        if (_answer == answer) return;
        // A new answer, an error or a new request closes the ticker of the old answer.
        Window?.Close();
        _answer = answer;
    }

    public void Open()
    {
        if (!_session.IsIdle || _session.ErrorMessage is not null || string.IsNullOrWhiteSpace(_session.Answer)) return;
        if (Window is { } existing)
        {
            existing.Activate();
            return;
        }
        var window = new TickerWindow(_session, _session.Answer);
        Window = window;
        window.Closed += (_, _) => Window = null;
        if (!Platform.WindowPrivacy.Current.TryShow(window)) window.Close();
    }

    /// <summary>Opens the ticker or pauses and resumes the open one. Returns the result for command feedback.</summary>
    public string? Toggle()
    {
        if (Window is { } open)
        {
            open.TogglePause();
            return open.IsPaused ? "Бегущая строка на паузе" : "Бегущая строка продолжается";
        }
        Open();
        return Window is null ? null : "Бегущая строка запущена";
    }

    public void Dispose()
    {
        _session.PropertyChanged -= OnSessionChanged;
        Window?.Close();
    }
}
