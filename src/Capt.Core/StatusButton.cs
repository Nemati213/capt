using System.ComponentModel;
using System.Text.RegularExpressions;

namespace Capt.Core;

/// <summary>
/// The Capt button of Stealth Mode: width, opacity and the scrolling answer.
/// Port of the status item part of CaptApp.swift. All members are used from the UI thread.
/// </summary>
public sealed partial class StatusButton : IDisposable
{
    public const int DefaultWidth = 60, MinWidth = 40, MaxWidth = 160, WidthStep = 10;
    public const int OpacitySteps = 10, SpeedStep = 6;
    /// <summary>Text height of the button in device-independent units; the viewport is Width − 12 wide.</summary>
    public const double TextHeight = 20, TextInset = 12;
    /// <summary>Pause before the text starts to move.</summary>
    public static readonly TimeSpan StartPause = TimeSpan.FromSeconds(0.65);
    public static readonly TimeSpan AutoStartDelay = TimeSpan.FromSeconds(5);

    private readonly CaptureSession _session;
    private readonly ISettingsStore _settings;
    private readonly TimeSpan _autoStartDelay;
    private CancellationTokenSource? _autoStart;

    public StatusButton(CaptureSession session, ISettingsStore settings, TimeSpan? autoStartDelay = null)
    {
        _session = session;
        _settings = settings;
        _autoStartDelay = autoStartDelay ?? AutoStartDelay;
        _session.PropertyChanged += OnSessionChanged;
    }

    /// <summary>Raised whenever the button needs to be drawn again.</summary>
    public event Action? Changed;

    private string? _selectedAnswer;
    private bool _hidden;
    // A streamed answer owns the running pass until it is stopped or replaced.
    private bool _streamPass;

    public void SetHidden(bool hidden)
    {
        _hidden = hidden;
        if (hidden) Clear();
    }

    public bool IsLive { get; private set; }
    public TextOutputSettings Style => IsLive ? _settings.Current.ActiveProfile.TranscriptOutput : _settings.Current.AnswerOutput;
    public event Action? PassFinished;
    /// <summary>Raised when a command notice has left the button. Unlike a pass, it never switches outputs.</summary>
    public event Action? NoticeFinished;
    public bool IsNotice { get; private set; }

    public int Width => Style.StatusItemWidth is >= MinWidth and <= MaxWidth and var width
        ? width : DefaultWidth;

    public int OpacityStep => Style.StatusItemOpacityStep is >= 1 and <= OpacitySteps and var step
        ? step : OpacitySteps;

    public double Opacity => OpacityStep / (double)OpacitySteps;

    /// <summary>Units per second, shared with the ticker window.</summary>
    public int Speed => Style.StatusItemScrollSpeed is >= 12 and <= 96 and int speed ? speed : 42;

    public StealthStatus? Status => _session.StealthStatus;

    /// <summary>The answer on one line while it scrolls through the button, otherwise null.</summary>
    public string? ScrollingText { get; private set; }

    public bool IsAutoStartPending => _autoStart is not null;

    /// <summary>The pass shows an answer that is still being generated. The view waits at its end for more.</summary>
    public bool IsGrowing { get; private set; }

    /// <summary>The new text continues the running pass, so the view keeps its position.</summary>
    public bool KeepsPosition { get; private set; }

    /// <summary>The answer the button may scroll: Stealth Mode, nothing in progress, no error.</summary>
    public string? AvailableAnswer =>
        !_hidden && _session is { IsStealthEnabled: true, IsIdle: true } && (_selectedAnswer is not null || _session.StealthStatus != Core.StealthStatus.Failed)
            ? _selectedAnswer ?? _session.Answer : null;

    public void SelectAnswer(string? text) => _selectedAnswer = text;

    /// <summary>
    /// One pass of a short command result through the button. Refused while the button is hidden, outside
    /// Stealth Mode, or busy with an answer, phrases or a pending pass, so nothing private is interrupted.
    /// </summary>
    public bool ShowNotice(string text)
    {
        if (_hidden || !_session.IsStealthEnabled || string.IsNullOrWhiteSpace(text) ||
            (ScrollingText is not null && !IsNotice) || IsAutoStartPending) return false;
        IsNotice = true;
        IsLive = false;
        ScrollingText = Whitespace().Replace(text, " ").Trim();
        Changed?.Invoke();
        return true;
    }

    public void ShowText(string text, bool live)
    {
        if (_hidden || !_session.IsStealthEnabled || string.IsNullOrWhiteSpace(text)) return;
        var line = Whitespace().Replace(text, " ").Trim();
        // The finished version of a streamed answer continues its pass instead of starting again.
        var continues = !live && Continues(line);
        CancelAutoStart();
        IsNotice = false;
        IsLive = live;
        IsGrowing = false;
        _streamPass = continues;
        KeepsPosition = continues;
        ScrollingText = line;
        Changed?.Invoke();
    }

    /// <summary>
    /// Scrolls an answer while it is generated. <paramref name="start"/> begins the pass. Later parts are
    /// ignored once the pass was stopped or replaced, and the finished answer then follows the usual rules.
    /// </summary>
    public void GrowText(string text, bool start)
    {
        if (_hidden || !_session.IsStealthEnabled || string.IsNullOrWhiteSpace(text)) return;
        var line = Whitespace().Replace(text, " ").Trim();
        var continues = Continues(line);
        if (!start && !continues) return;
        CancelAutoStart();
        IsNotice = false;
        IsLive = false;
        IsGrowing = true;
        _streamPass = true;
        KeepsPosition = continues;
        ScrollingText = line;
        Changed?.Invoke();
    }

    private bool Continues(string line) => _streamPass && ScrollingText is { } current && !IsLive && !IsNotice &&
                                           line.StartsWith(current, StringComparison.Ordinal);

    public void Clear()
    {
        CancelAutoStart();
        Stop();
    }

    public void AdjustWidth(int steps)
    {
        var updated = Math.Clamp(Width + steps * WidthStep, MinWidth, MaxWidth);
        if (updated == Width) return;
        _settings.Update(_ => Style.StatusItemWidth = updated);
        Changed?.Invoke();
    }

    public void AdjustOpacity(int steps)
    {
        var updated = Math.Clamp(OpacityStep + steps, 1, OpacitySteps);
        if (updated == OpacityStep) return;
        _settings.Update(_ => Style.StatusItemOpacityStep = updated);
        Changed?.Invoke();
    }

    /// <summary>Changes the speed; a running pass keeps its position and continues at the new speed.</summary>
    public void AdjustSpeed(int steps)
    {
        if (IsLive) _settings.Update(_ => Style.StatusItemScrollSpeed = Math.Clamp(Speed + steps * SpeedStep, 12, 96));
        else _session.TickerSpeed += steps * SpeedStep;
    }

    /// <summary>Starts one pass of the answer, or stops the running one. Cancels the automatic pass.</summary>
    public void Toggle()
    {
        CancelAutoStart();
        if (ScrollingText is not null) Stop();
        else Start();
    }

    public void CancelAutoStart()
    {
        _autoStart?.Cancel();
        _autoStart = null;
    }

    /// <summary>Called by the view when the text has left the button.</summary>
    public void Finish()
    {
        if (ScrollingText is null) return;
        var notice = IsNotice;
        Stop();
        if (notice) NoticeFinished?.Invoke();
        else PassFinished?.Invoke();
    }

    private void Start()
    {
        if (AvailableAnswer is not { } answer) return;
        ShowText(answer, live: false);
    }

    private void Stop()
    {
        _streamPass = false;
        IsGrowing = false;
        KeepsPosition = false;
        if (ScrollingText is null) return;
        ScrollingText = null;
        IsLive = false;
        IsNotice = false;
        Changed?.Invoke();
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CaptureSession.IsStealthEnabled) && !_session.IsStealthEnabled)
        {
            _selectedAnswer = null;
            Clear();
        }
        if (e.PropertyName != nameof(CaptureSession.StealthStatus)) return;
        // A status change cancels the pending pass and the running one, and redraws the button.
        CancelAutoStart();
        var ready = _session.StealthStatus == Core.StealthStatus.Ready;
        if (ready && _streamPass && ScrollingText is not null)
        {
            // The streamed pass is already running. Its finished text arrives through ShowText.
            IsGrowing = false;
            Changed?.Invoke();
            return;
        }
        _streamPass = false;
        IsGrowing = false;
        KeepsPosition = false;
        var start = ready && _settings.Current.AnswerOutput.Destination == TextDestination.Taskbar;
        if (!IsLive || start)
        {
            IsLive = false;
            IsNotice = false;
            ScrollingText = null;
        }
        Changed?.Invoke();
        if (start && !_hidden) _ = AutoStartAsync();
    }

    private async Task AutoStartAsync()
    {
        var autoStart = new CancellationTokenSource();
        _autoStart = autoStart;
        try
        {
            await Task.Delay(_autoStartDelay, autoStart.Token);
        }
        catch (TaskCanceledException)
        {
            return;
        }
        if (_autoStart != autoStart) return;
        _autoStart = null;
        Start();
    }

    public void Dispose()
    {
        CancelAutoStart();
        _session.PropertyChanged -= OnSessionChanged;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

/// <summary>Where the Capt button sits on the taskbar: just before the notification area, like a menu bar item.</summary>
public static class StatusButtonPlacement
{
    /// <summary>
    /// Frame of the button in pixels. <paramref name="notifyArea"/> is the tray and clock, when the taskbar reports it.
    /// A horizontal taskbar gets a button of its full height, a vertical one a button of its full width.
    /// </summary>
    public static PixelRect Frame(PixelRect taskbar, PixelRect? notifyArea, double scale, int widthDip)
    {
        var gap = (int)Math.Round(4 * scale);
        if (taskbar.Width >= taskbar.Height)
        {
            var width = (int)Math.Round(widthDip * scale);
            var right = notifyArea is { IsEmpty: false } notify ? notify.X : taskbar.Right;
            var x = Math.Max(taskbar.X, right - gap - width);
            return new PixelRect(x, taskbar.Y, Math.Min(width, right - x), taskbar.Height);
        }
        var height = (int)Math.Round(32 * scale);
        var bottom = notifyArea is { IsEmpty: false } area ? area.Y : taskbar.Bottom;
        var y = Math.Max(taskbar.Y, bottom - gap - height);
        return new PixelRect(taskbar.X, y, taskbar.Width, Math.Min(height, bottom - y));
    }
}
