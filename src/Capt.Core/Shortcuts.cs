namespace Capt.Core;

public enum ShortcutDirection
{
    Left, Down, Up, Right
}

public static class ShortcutDirections
{
    public static int PageDelta(this ShortcutDirection direction) =>
        direction is ShortcutDirection.Left or ShortcutDirection.Up ? -1 : 1;
}

public interface IHotkeyPlatform
{
    bool Register(int id, Hotkey key);
    void Unregister(int id);
    bool AreModifiersDown(HotkeyModifiers modifiers);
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

/// <summary>Owns registrations on the UI thread. A combination can change targets without releasing it to Windows.</summary>
public sealed class GlobalShortcuts
{
    private readonly IHotkeyPlatform _platform;
    private readonly bool _answerKeysEnabled;
    private readonly bool _statusKeysEnabled;
    private readonly TimeSpan _retryInterval;
    private readonly TimeSpan _chordWatchInterval;
    private ShortcutMap _map;
    private readonly Dictionary<Hotkey, int> _owned = [];
    private readonly Dictionary<int, Hotkey> _keys = [];
    private readonly Dictionary<Hotkey, ShortcutCommand> _bindings = [];
    private readonly Dictionary<int, ShortcutCommand> _pressed = [];
    private readonly Dictionary<Hotkey, ShortcutDirection> _directions = [];
    private readonly List<string> _unavailable = [];
    private int _nextId;
    private ShortcutCommand? _chord;
    private bool _stealth;
    private bool _pinned;
    private bool _started;
    private CancellationTokenSource? _retry;
    private CancellationTokenSource? _chordWatch;
    private Action<CaptAction>? _onAction;
    private Func<StealthEvent, bool>? _onStealthEvent;

    public GlobalShortcuts(IHotkeyPlatform platform, TimeSpan? retryInterval = null, TimeSpan? chordWatchInterval = null,
                           bool answerKeysEnabled = true, bool statusKeysEnabled = true, ShortcutMap? map = null)
    {
        _platform = platform;
        _map = map?.Copy() ?? new();
        _answerKeysEnabled = answerKeysEnabled;
        _statusKeysEnabled = statusKeysEnabled;
        _retryInterval = retryInterval ?? TimeSpan.FromSeconds(3);
        _chordWatchInterval = chordWatchInterval ?? TimeSpan.FromMilliseconds(30);
    }

    public bool IsChordActive => _chord != null;
    public IReadOnlyList<string> Unavailable => _unavailable;
    public string? ShortcutFor(CaptAction action) => Registered(ShortcutCommand.For(action));
    public string? MenuAnswerShortcut => Registered(ShortcutCommand.For(StealthKey.MenuAnswer));

    // An editor can consume a registered press instead of accidentally running a command.
    public Func<Hotkey, bool>? Editing { get; set; }

    private string? Registered(ShortcutCommand command) =>
        _bindings.Where(pair => pair.Value == command).Select(pair => pair.Key.ToString()).FirstOrDefault();

    private bool Required(ShortcutCommand command)
    {
        if (command.Stealth is not { } key) return _stealth ? command.InStealthMode : command.InNormalMode;
        if (!_stealth) return false;
        return key switch
        {
            StealthKey.ExtendPin or StealthKey.Scroll => _answerKeysEnabled && _pinned,
            >= StealthKey.MenuAnswer => _statusKeysEnabled,
            _ => _answerKeysEnabled
        };
    }

    public void Start(bool stealthEnabled, Action<CaptAction> onAction, Func<StealthEvent, bool> onStealthEvent)
    {
        _onAction = onAction;
        _onStealthEvent = onStealthEvent;
        _started = true;
        SetStealthEnabled(stealthEnabled);
    }

    public void SetStealthEnabled(bool enabled)
    {
        _stealth = enabled;
        if (!enabled && IsChordActive) CancelChord();
        else Refresh();
    }

    public void SetAnswerPinned(bool pinned)
    {
        _pinned = pinned;
        Refresh();
    }

    public bool CanRegister(Hotkey key)
    {
        if (_owned.ContainsKey(key)) return true;
        if (!Acquire(key)) return false;
        Release(key);
        return true;
    }

    // Keep every original registration until all changed keys and the settings file have been secured.
    public string? TryApply(ShortcutMap draft, ISettingsStore settings)
    {
        foreach (var command in ShortcutCommand.All)
            if (draft.Problem(command) is { } problem) return $"{command.Title}. {problem}";

        var added = new List<Hotkey>();
        var saved = false;
        try
        {
            foreach (var command in ShortcutCommand.All)
            {
                if (draft.Active(command) is not { } key || _owned.ContainsKey(key) || _map.Active(command) == key) continue;
                if (!Acquire(key)) return $"{key} недоступно. Проверьте другие приложения и раскладки с AltGr.";
                added.Add(key);
            }
            if (!settings.TrySaveShortcuts(draft.Copy())) return "Не удалось записать настройки. Сочетания не изменены.";
            saved = true;
        }
        finally
        {
            if (!saved)
                foreach (var key in added) Release(key);
        }

        _map = draft.Copy();
        _pressed.Clear();
        CancelChord();
        return null;
    }

    private bool Acquire(Hotkey key)
    {
        if (_owned.ContainsKey(key)) return true;
        do { _nextId = _nextId % 0xBFFF + 1; } while (_keys.ContainsKey(_nextId));
        if (!_platform.Register(_nextId, key)) return false;
        _owned.Add(key, _nextId);
        _keys.Add(_nextId, key);
        return true;
    }

    private void Release(Hotkey key)
    {
        var id = _owned[key];
        _platform.Unregister(id);
        _pressed.Remove(id);
        _keys.Remove(id);
        _owned.Remove(key);
    }

    private void Refresh()
    {
        _bindings.Clear();
        _directions.Clear();
        _unavailable.Clear();
        var retry = false;
        if (_started)
        {
            foreach (var command in ShortcutCommand.All)
            {
                if (!Required(command) || _map.Active(command) is not { } key) continue;
                if (Acquire(key)) _bindings[key] = command;
                else
                {
                    retry = true;
                    if (_map.Fallback(command) is { } fallback && Acquire(fallback)) _bindings[fallback] = command;
                    else _unavailable.Add(key.ToString());
                }
            }

            if (_chord != null && _map[_chord] is { } held)
            {
                foreach (var direction in _chord.Directions)
                {
                    var key = new Hotkey(direction, held.Modifiers);
                    if (!Acquire(key)) continue;
                    _directions[key] = direction switch
                    {
                        ShortcutKey.Left or ShortcutKey.H => ShortcutDirection.Left,
                        ShortcutKey.Up => ShortcutDirection.Up,
                        ShortcutKey.Down => ShortcutDirection.Down,
                        _ => ShortcutDirection.Right
                    };
                }
            }
        }

        foreach (var key in _owned.Keys.Where(k => !_bindings.ContainsKey(k) && !_directions.ContainsKey(k)).ToList())
            Release(key);
        if (!retry)
        {
            _retry?.Cancel();
            _retry = null;
        }
        else if (_retry == null)
        {
            _retry = new();
            _ = RetryAsync(_retry.Token);
        }
    }

    private async Task RetryAsync(CancellationToken token)
    {
        try { await Task.Delay(_retryInterval, token); }
        catch (TaskCanceledException) { return; }
        if (token.IsCancellationRequested) return;
        _retry = null;
        Refresh();
    }

    public void Handle(int id, bool pressed)
    {
        if (!_keys.TryGetValue(id, out var key)) return;
        if (_directions.TryGetValue(key, out var direction))
        {
            _pressed.Remove(id);
            if (pressed)
            {
                switch (_chord?.Stealth)
                {
                    case StealthKey.Answer: Raise(new StealthEvent.Page(direction)); break;
                    case StealthKey.Corner: Raise(new StealthEvent.SetCorner(direction)); break;
                    case StealthKey.Nudge: Raise(new StealthEvent.Nudge(direction)); break;
                }
            }
            return;
        }
        if (!_bindings.TryGetValue(key, out var command)) return;
        if (pressed)
        {
            if (command.Action == CaptAction.HideContent)
            {
                _onAction?.Invoke(CaptAction.HideContent);
                return;
            }
            if (Editing?.Invoke(key) == true) return;
            _pressed[id] = command;
        }
        else if (!_pressed.Remove(id, out var original) || original != command) return;

        if (command.Action is { } action)
        {
            if (!pressed) _onAction?.Invoke(action);
            return;
        }

        if (pressed && command.Stealth is StealthKey.Answer or StealthKey.Pin or StealthKey.MenuAnswer)
            Raise(new StealthEvent.AnswerShortcutPressed());

        switch (command.Stealth)
        {
            case StealthKey.Answer or StealthKey.Corner or StealthKey.Nudge:
                if (pressed) BeginChord(command, key.Modifiers);
                else if (_chord == command) CancelChord();
                break;
            case StealthKey.Previous when pressed: Raise(new StealthEvent.Page(ShortcutDirection.Up)); break;
            case StealthKey.Next when pressed: Raise(new StealthEvent.Page(ShortcutDirection.Down)); break;
            case StealthKey.Pin when !pressed && (_chord == null || _chord.Stealth == StealthKey.Answer):
                Raise(new StealthEvent.TogglePin());
                break;
            case StealthKey.Scroll when !pressed && _chord == null: Raise(new StealthEvent.ScrollAnswer()); break;
            case StealthKey.ExtendPin when !pressed: Raise(new StealthEvent.ExtendPin()); break;
            case StealthKey.LessOpaque when !pressed: Raise(new StealthEvent.AdjustOpacity(-1)); break;
            case StealthKey.MoreOpaque when !pressed: Raise(new StealthEvent.AdjustOpacity(1)); break;
            case StealthKey.MenuAnswer when !pressed: Raise(new StealthEvent.ToggleMenuAnswer()); break;
            case StealthKey.LessOpaqueMenu when !pressed: Raise(new StealthEvent.AdjustMenuOpacity(-1)); break;
            case StealthKey.MoreOpaqueMenu when !pressed: Raise(new StealthEvent.AdjustMenuOpacity(1)); break;
            case StealthKey.NarrowerMenu when !pressed: Raise(new StealthEvent.AdjustMenuWidth(-1)); break;
            case StealthKey.WiderMenu when !pressed: Raise(new StealthEvent.AdjustMenuWidth(1)); break;
            case StealthKey.SlowerMenu when !pressed: Raise(new StealthEvent.AdjustMenuSpeed(-1)); break;
            case StealthKey.FasterMenu when !pressed: Raise(new StealthEvent.AdjustMenuSpeed(1)); break;
        }
    }

    private void BeginChord(ShortcutCommand command, HotkeyModifiers modifiers)
    {
        if (_chord?.Stealth == StealthKey.Answer && command != _chord) CancelChord();
        if (_chord != null) return;
        if (command.Stealth == StealthKey.Answer && !Raise(new StealthEvent.ShowAnswer())) return;
        _chord = command;
        if (command.Stealth != StealthKey.Answer) Raise(new StealthEvent.BeginPositioning());
        Refresh();
        if (modifiers == HotkeyModifiers.None) return;
        _chordWatch = new();
        _ = WatchModifiersAsync(modifiers, _chordWatch.Token);
    }

    private async Task WatchModifiersAsync(HotkeyModifiers modifiers, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { await Task.Delay(_chordWatchInterval, token); }
            catch (TaskCanceledException) { return; }
            if (!token.IsCancellationRequested && !_platform.AreModifiersDown(modifiers))
            {
                CancelChord();
                return;
            }
        }
    }

    public void CancelChord()
    {
        _chordWatch?.Cancel();
        _chordWatch = null;
        var previewing = _chord?.Stealth == StealthKey.Answer;
        _chord = null;
        Refresh();
        if (previewing) Raise(new StealthEvent.HideAnswer());
    }

    public void Stop()
    {
        _started = false;
        CancelChord();
        _onAction = null;
        _onStealthEvent = null;
        Editing = null;
    }

    private bool Raise(StealthEvent stealthEvent) => _onStealthEvent?.Invoke(stealthEvent) ?? false;
}
