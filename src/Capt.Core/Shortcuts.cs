namespace Capt.Core;

/// <summary>Keys Capt binds after the Ctrl+Alt prefix.</summary>
public enum ShortcutKey
{
    O, R, S, Enter, Comma, K, T, U, E, D, G, B,
    A, Z, X, Left, Down, Up, Right, H, J, L, P,
    LeftBracket, RightBracket, M, Period, Semicolon, Minus, Equal, Digit9, Digit0
}

public enum ShortcutDirection
{
    Left, Down, Up, Right
}

public static class ShortcutDirections
{
    public static int PageDelta(this ShortcutDirection direction) =>
        direction is ShortcutDirection.Left or ShortcutDirection.Up ? -1 : 1;
}

/// <summary>Registers system-wide Ctrl+Alt hotkeys. Implemented with Win32 in the app.</summary>
public interface IHotkeyPlatform
{
    /// <summary>
    /// Registers Ctrl+Alt+<paramref name="key"/> under <paramref name="id"/>. Returns false when another app owns it
    /// or when it types a character through AltGr in an installed keyboard layout.
    /// The platform reports a press and, later, the release of the key through the shortcuts' Handle method.
    /// </summary>
    bool Register(int id, ShortcutKey key);

    void Unregister(int id);

    /// <summary>Whether both Ctrl and Alt are still held.</summary>
    bool AreModifiersDown();
}

/// <summary>Events of Stealth Mode shortcuts. The handler returns whether the event took effect.</summary>
public abstract record StealthEvent
{
    public sealed record AnswerShortcutPressed : StealthEvent;
    public sealed record ShowAnswer : StealthEvent;
    public sealed record HideAnswer : StealthEvent;
    public sealed record Page(ShortcutDirection Direction) : StealthEvent;
    public sealed record SetCorner(ShortcutDirection Direction) : StealthEvent;
    public sealed record Nudge(ShortcutDirection Direction) : StealthEvent;
    public sealed record BeginPositioning : StealthEvent;
    public sealed record TogglePin : StealthEvent;
    public sealed record ExtendPin : StealthEvent;
    public sealed record ScrollAnswer : StealthEvent;
    public sealed record ToggleMenuAnswer : StealthEvent;
    public sealed record AdjustOpacity(int Steps) : StealthEvent;
    public sealed record AdjustMenuOpacity(int Steps) : StealthEvent;
    public sealed record AdjustMenuWidth(int Steps) : StealthEvent;
    public sealed record AdjustMenuSpeed(int Steps) : StealthEvent;
}

/// <summary>
/// Global shortcuts of Capt, ported from GlobalShortcuts.swift. Normal commands run on key release.
/// Capture commands fall back to E and D when R or S are taken, and Capt keeps retrying the primary keys.
/// In Stealth Mode, holding A, Z or X starts a chord that temporarily binds the arrow keys.
/// All members are used from the UI thread.
/// </summary>
public sealed class GlobalShortcuts
{
    private const int AlternateOffset = 50;

    private enum StealthKey
    {
        Answer = 100, Corner, Left, Down, Up, Right, H, J, L, Nudge,
        Pin, LessOpaque, MoreOpaque, MenuAnswer, MoreOpaqueMenu, ExtendPin,
        NarrowerMenu, WiderMenu, SlowerMenu, FasterMenu
    }

    // Keys of the answer line (StealthAnswerPanel.swift).
    private static readonly StealthKey[] AnswerLineKeys =
    [
        StealthKey.Answer, StealthKey.Corner, StealthKey.Nudge, StealthKey.J, StealthKey.Pin, StealthKey.LessOpaque,
        StealthKey.MoreOpaque
    ];

    // Keys of the status button and its scrolling answer (the macOS status item).
    private static readonly StealthKey[] StatusKeys =
    [
        StealthKey.MenuAnswer, StealthKey.MoreOpaqueMenu, StealthKey.NarrowerMenu, StealthKey.WiderMenu,
        StealthKey.SlowerMenu, StealthKey.FasterMenu
    ];

    private static readonly StealthKey[] Arrows = [StealthKey.Left, StealthKey.Down, StealthKey.Up, StealthKey.Right];

    private readonly IHotkeyPlatform _platform;
    private readonly bool _answerKeysEnabled;
    private readonly bool _statusKeysEnabled;
    private readonly TimeSpan _retryInterval;
    private readonly TimeSpan _chordWatchInterval;
    private readonly Dictionary<CaptAction, bool> _registered = []; // Value: uses the alternate key.
    private readonly HashSet<StealthKey> _stealthKeys = [];
    private readonly HashSet<StealthKey> _chordKeys = [];
    private bool _scrollKey;
    private StealthKey? _chord;
    private bool _didUseLForPaging;
    private bool _isStealthEnabled;
    private bool _isRecording;
    private bool _isAnswerPinned;
    private bool _started;
    private CancellationTokenSource? _retry;
    private CancellationTokenSource? _chordWatch;
    private Action<CaptAction>? _onAction;
    private Func<StealthEvent, bool>? _onStealthEvent;

    /// <param name="answerKeysEnabled">Whether Stealth Mode binds the answer-line keys (A, Z, X, J, L, P, ;, [, ]).</param>
    /// <param name="statusKeysEnabled">Whether Stealth Mode binds the status button keys (M, ., -, =, 9, 0).</param>
    /// <remarks>Pass false for a group the app has nothing to show for, so its keys stay free for other apps.</remarks>
    public GlobalShortcuts(IHotkeyPlatform platform, TimeSpan? retryInterval = null, TimeSpan? chordWatchInterval = null,
                           bool answerKeysEnabled = true, bool statusKeysEnabled = true)
    {
        _platform = platform;
        _answerKeysEnabled = answerKeysEnabled;
        _statusKeysEnabled = statusKeysEnabled;
        _retryInterval = retryInterval ?? TimeSpan.FromSeconds(3);
        _chordWatchInterval = chordWatchInterval ?? TimeSpan.FromMilliseconds(30);
    }

    /// <summary>Whether a Stealth chord (A, Z or X held) is active. Used by tests and diagnostics.</summary>
    public bool IsChordActive => _chord is not null;

    private IEnumerable<StealthKey> RequiredStealthKeys
    {
        get
        {
            IEnumerable<StealthKey> keys = [];
            if (_answerKeysEnabled)
                keys = _isAnswerPinned ? AnswerLineKeys.Append(StealthKey.ExtendPin) : AnswerLineKeys;
            return _statusKeysEnabled ? keys.Concat(StatusKeys) : keys;
        }
    }

    private bool NeedsScrollKey => _answerKeysEnabled && _isStealthEnabled && (_isAnswerPinned || _chord == StealthKey.Answer);

    private IEnumerable<CaptAction> EnabledActions =>
        CaptActions.All.Where(action => !_isStealthEnabled ||
            (!action.IsMenuOnlyInStealth() && (action != CaptAction.SendTranscript || _isRecording)));

    public void SetRecording(bool recording)
    {
        if (_isRecording == recording) return;
        _isRecording = recording;
        if (!_started || !_isStealthEnabled) return;
        if (recording) RegisterPending();
        else UnregisterAction(CaptAction.SendTranscript);
        ScheduleRetry();
    }

    /// <summary>Shortcuts Capt wants but cannot own right now. Intentionally released ones are not listed.</summary>
    public IReadOnlyList<string> Unavailable
    {
        get
        {
            var result = EnabledActions.Where(action => !_registered.ContainsKey(action))
                                       .Select(action => action.Shortcut()).ToList();
            if (_isStealthEnabled)
            {
                result.AddRange(RequiredStealthKeys.Where(key => !_stealthKeys.Contains(key))
                                                   .Select(key => CaptActions.Prefix + Label(key)));
                if (_answerKeysEnabled && _isAnswerPinned && !_scrollKey) result.Add(CaptActions.Prefix + Label(StealthKey.L));
            }
            return result;
        }
    }

    /// <summary>The shortcut that currently triggers the action, or null when none is registered.</summary>
    public string? ShortcutFor(CaptAction action) =>
        _registered.TryGetValue(action, out var alternate)
            ? CaptActions.Prefix + (alternate ? action.AlternateKeyLabel() : action.KeyLabel())
            : null;

    public string? MenuAnswerShortcut =>
        _stealthKeys.Contains(StealthKey.MenuAnswer) ? CaptActions.Prefix + "M" : null;

    public void Start(bool stealthEnabled, Action<CaptAction> onAction, Func<StealthEvent, bool> onStealthEvent)
    {
        _onAction = onAction;
        _onStealthEvent = onStealthEvent;
        _started = true;
        SetStealthEnabled(stealthEnabled);
    }

    public void SetStealthEnabled(bool enabled)
    {
        _isStealthEnabled = enabled;
        if (enabled)
        {
            foreach (var action in _registered.Keys.Except(EnabledActions).ToList())
                UnregisterAction(action);
            RegisterStealthKeys();
        }
        else
        {
            CancelChord();
            foreach (var key in _stealthKeys) _platform.Unregister((int)key);
            _stealthKeys.Clear();
        }
        if (!_started) return;
        RegisterPending();
        ScheduleRetry();
    }

    public void SetAnswerPinned(bool pinned)
    {
        _isAnswerPinned = pinned;
        if (pinned && _isStealthEnabled)
        {
            RegisterStealthKeys();
        }
        else if (_stealthKeys.Remove(StealthKey.ExtendPin))
        {
            _platform.Unregister((int)StealthKey.ExtendPin);
        }
        UpdateScrollKey();
        ScheduleRetry();
    }

    /// <summary>Called by the platform when a registered hotkey is pressed or released.</summary>
    public void Handle(int id, bool pressed)
    {
        if (ActionFor(id) is { } action)
        {
            if (!_registered.ContainsKey(action)) return;
            if (action == CaptAction.SaveKey && _isStealthEnabled)
            {
                // K shares its registration with paging back in Stealth Mode.
                if (pressed) Raise(new StealthEvent.Page(ShortcutDirection.Up));
                return;
            }
            if (pressed) return;
            // Comma shares its registration with Settings outside Stealth Mode.
            if (action == CaptAction.Settings && _isStealthEnabled) Raise(new StealthEvent.AdjustMenuOpacity(-1));
            else _onAction?.Invoke(action);
            return;
        }

        if (!Enum.IsDefined(typeof(StealthKey), id) || !_isStealthEnabled) return;
        var key = (StealthKey)id;

        if (key == StealthKey.L && _scrollKey)
        {
            if (pressed && _chord == StealthKey.Answer)
            {
                _didUseLForPaging = true;
                Raise(new StealthEvent.Page(ShortcutDirection.Right));
            }
            else if (!pressed)
            {
                if (!_didUseLForPaging && _chord is null && _isAnswerPinned) Raise(new StealthEvent.ScrollAnswer());
                _didUseLForPaging = false;
            }
        }
        else if (_stealthKeys.Contains(key))
        {
            if (pressed && key is StealthKey.Answer or StealthKey.Pin or StealthKey.MenuAnswer)
                Raise(new StealthEvent.AnswerShortcutPressed());

            switch (key)
            {
                case StealthKey.Answer or StealthKey.Corner or StealthKey.Nudge:
                    if (pressed) BeginChord(key);
                    else if (_chord == key) CancelChord();
                    break;
                case StealthKey.J when pressed:
                    Raise(new StealthEvent.Page(ShortcutDirection.Down));
                    break;
                case StealthKey.Pin when !pressed && (_chord is null || _chord == StealthKey.Answer):
                    Raise(new StealthEvent.TogglePin());
                    break;
                case StealthKey.ExtendPin when !pressed: Raise(new StealthEvent.ExtendPin()); break;
                case StealthKey.LessOpaque when !pressed: Raise(new StealthEvent.AdjustOpacity(-1)); break;
                case StealthKey.MoreOpaque when !pressed: Raise(new StealthEvent.AdjustOpacity(1)); break;
                case StealthKey.MenuAnswer when !pressed: Raise(new StealthEvent.ToggleMenuAnswer()); break;
                case StealthKey.MoreOpaqueMenu when !pressed: Raise(new StealthEvent.AdjustMenuOpacity(1)); break;
                case StealthKey.NarrowerMenu when !pressed: Raise(new StealthEvent.AdjustMenuWidth(-1)); break;
                case StealthKey.WiderMenu when !pressed: Raise(new StealthEvent.AdjustMenuWidth(1)); break;
                case StealthKey.SlowerMenu when !pressed: Raise(new StealthEvent.AdjustMenuSpeed(-1)); break;
                case StealthKey.FasterMenu when !pressed: Raise(new StealthEvent.AdjustMenuSpeed(1)); break;
            }
        }
        else if (pressed && _chordKeys.Contains(key) && Direction(key) is { } direction && _chord is { } chord)
        {
            switch (chord)
            {
                case StealthKey.Answer: Raise(new StealthEvent.Page(direction)); break;
                case StealthKey.Corner: Raise(new StealthEvent.SetCorner(direction)); break;
                case StealthKey.Nudge: Raise(new StealthEvent.Nudge(direction)); break;
            }
        }
    }

    public void CancelChord()
    {
        _chordWatch?.Cancel();
        _chordWatch = null;
        foreach (var key in _chordKeys) _platform.Unregister((int)key);
        _chordKeys.Clear();
        var wasPreviewing = _chord == StealthKey.Answer;
        _chord = null;
        UpdateScrollKey();
        if (wasPreviewing) Raise(new StealthEvent.HideAnswer());
    }

    public void Stop()
    {
        _retry?.Cancel();
        _retry = null;
        SetStealthEnabled(false);
        _started = false;
        foreach (var action in _registered.Keys.ToList()) UnregisterAction(action);
        _onAction = null;
    }

    private void BeginChord(StealthKey key)
    {
        if (_chord == StealthKey.Answer && key != StealthKey.Answer) CancelChord();
        if (_chord is not null) return;
        if (key == StealthKey.Answer && !Raise(new StealthEvent.ShowAnswer())) return;
        _chord = key;
        if (key != StealthKey.Answer) Raise(new StealthEvent.BeginPositioning());
        UpdateScrollKey();
        var keys = key == StealthKey.Answer ? Arrows.Append(StealthKey.H) : Arrows;
        foreach (var direction in keys)
            if (_platform.Register((int)direction, KeyFor(direction))) _chordKeys.Add(direction);

        // End the chord even if a modifier is released before the letter.
        var watch = new CancellationTokenSource();
        _chordWatch = watch;
        _ = WatchModifiersAsync(watch.Token);
    }

    private async Task WatchModifiersAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_chordWatchInterval, token);
            }
            catch (TaskCanceledException)
            {
                return;
            }
            if (token.IsCancellationRequested) return;
            if (!_platform.AreModifiersDown())
            {
                CancelChord();
                return;
            }
        }
    }

    private void RegisterStealthKeys()
    {
        if (!_started) return;
        foreach (var key in RequiredStealthKeys.Where(key => !_stealthKeys.Contains(key)).ToList())
            if (_platform.Register((int)key, KeyFor(key))) _stealthKeys.Add(key);
    }

    private void UpdateScrollKey()
    {
        if (NeedsScrollKey)
        {
            if (!_scrollKey && _started) _scrollKey = _platform.Register((int)StealthKey.L, ShortcutKey.L);
        }
        else if (_scrollKey)
        {
            _platform.Unregister((int)StealthKey.L);
            _scrollKey = false;
            _didUseLForPaging = false;
        }
    }

    private bool NeedsRetry =>
        EnabledActions.Any(action => !_registered.TryGetValue(action, out var alternate) || alternate) ||
        (_isStealthEnabled && (_stealthKeys.Count < RequiredStealthKeys.Count() ||
                               (_answerKeysEnabled && _isAnswerPinned && !_scrollKey)));

    private void ScheduleRetry()
    {
        if (_retry is not null || !NeedsRetry) return;
        var retry = new CancellationTokenSource();
        _retry = retry;
        _ = RetryAsync(retry);
    }

    private async Task RetryAsync(CancellationTokenSource retry)
    {
        try
        {
            while (!retry.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(_retryInterval, retry.Token);
                }
                catch (TaskCanceledException)
                {
                    return;
                }
                if (!NeedsRetry) return;
                RegisterPending();
                if (_isStealthEnabled)
                {
                    RegisterStealthKeys();
                    UpdateScrollKey();
                }
            }
        }
        finally
        {
            if (_retry == retry) _retry = null;
        }
    }

    private void RegisterPending()
    {
        foreach (var action in EnabledActions)
        {
            if (_registered.TryGetValue(action, out var alternate) && !alternate) continue;
            if (_platform.Register(PrimaryId(action), PrimaryKey(action)))
            {
                if (alternate) _platform.Unregister(AlternateId(action));
                _registered[action] = false;
            }
            else if (!_registered.ContainsKey(action) && AlternateKey(action) is { } fallback &&
                     _platform.Register(AlternateId(action), fallback))
            {
                _registered[action] = true;
            }
        }
    }

    private void UnregisterAction(CaptAction action)
    {
        if (!_registered.Remove(action, out var alternate)) return;
        _platform.Unregister(alternate ? AlternateId(action) : PrimaryId(action));
    }

    private bool Raise(StealthEvent stealthEvent) => _onStealthEvent?.Invoke(stealthEvent) ?? false;

    private static int PrimaryId(CaptAction action) => (int)action + 1;
    private static int AlternateId(CaptAction action) => (int)action + 1 + AlternateOffset;

    private static CaptAction? ActionFor(int id)
    {
        var index = id > AlternateOffset && id <= AlternateOffset + CaptActions.All.Count ? id - AlternateOffset - 1 : id - 1;
        return id is > 0 and < 100 && index >= 0 && index < CaptActions.All.Count ? (CaptAction)index : null;
    }

    private static ShortcutKey PrimaryKey(CaptAction action) => action switch
    {
        CaptAction.ToggleWindow => ShortcutKey.O,
        CaptAction.CaptureRegion => ShortcutKey.R,
        CaptAction.CaptureScreen => ShortcutKey.S,
        CaptAction.Send => ShortcutKey.Enter,
        CaptAction.ToggleRecording => ShortcutKey.B,
        CaptAction.SendTranscript => ShortcutKey.G,
        CaptAction.Settings => ShortcutKey.Comma,
        CaptAction.SaveKey => ShortcutKey.K,
        CaptAction.ToggleStealth => ShortcutKey.T,
        CaptAction.Quit => ShortcutKey.U,
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private static ShortcutKey? AlternateKey(CaptAction action) => action switch
    {
        CaptAction.CaptureRegion => ShortcutKey.E,
        CaptAction.CaptureScreen => ShortcutKey.D,
        _ => null
    };

    private static ShortcutKey KeyFor(StealthKey key) => key switch
    {
        StealthKey.Answer => ShortcutKey.A,
        StealthKey.Corner => ShortcutKey.Z,
        StealthKey.Nudge => ShortcutKey.X,
        StealthKey.Left => ShortcutKey.Left,
        StealthKey.Down => ShortcutKey.Down,
        StealthKey.Up => ShortcutKey.Up,
        StealthKey.Right => ShortcutKey.Right,
        StealthKey.H => ShortcutKey.H,
        StealthKey.J => ShortcutKey.J,
        StealthKey.L => ShortcutKey.L,
        StealthKey.Pin => ShortcutKey.P,
        StealthKey.LessOpaque => ShortcutKey.LeftBracket,
        StealthKey.MoreOpaque => ShortcutKey.RightBracket,
        StealthKey.MenuAnswer => ShortcutKey.M,
        StealthKey.MoreOpaqueMenu => ShortcutKey.Period,
        StealthKey.ExtendPin => ShortcutKey.Semicolon,
        StealthKey.NarrowerMenu => ShortcutKey.Minus,
        StealthKey.WiderMenu => ShortcutKey.Equal,
        StealthKey.SlowerMenu => ShortcutKey.Digit9,
        StealthKey.FasterMenu => ShortcutKey.Digit0,
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    private static string Label(StealthKey key) => key switch
    {
        StealthKey.Answer => "A",
        StealthKey.Corner => "Z",
        StealthKey.Nudge => "X",
        StealthKey.J => "J",
        StealthKey.L => "L",
        StealthKey.Pin => "P",
        StealthKey.LessOpaque => "[",
        StealthKey.MoreOpaque => "]",
        StealthKey.MenuAnswer => "M",
        StealthKey.MoreOpaqueMenu => ".",
        StealthKey.ExtendPin => ";",
        StealthKey.NarrowerMenu => "-",
        StealthKey.WiderMenu => "=",
        StealthKey.SlowerMenu => "9",
        StealthKey.FasterMenu => "0",
        _ => ""
    };

    private static ShortcutDirection? Direction(StealthKey key) => key switch
    {
        StealthKey.Left or StealthKey.H => ShortcutDirection.Left,
        StealthKey.Down => ShortcutDirection.Down,
        StealthKey.Up => ShortcutDirection.Up,
        StealthKey.Right => ShortcutDirection.Right,
        _ => null
    };
}
