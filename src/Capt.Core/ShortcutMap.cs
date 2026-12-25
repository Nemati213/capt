using System.Text.Json;
using System.Text.Json.Serialization;

namespace Capt.Core;

// Numeric values are Win32 virtual keys and MOD_* flags. Settings store names, not ordinals.
public enum ShortcutKey
{
    Backspace = 8, Enter = 13, Space = 32, PageUp, PageDown, End, Home, Left, Up, Right, Down,
    Insert = 45, Delete,
    Digit0 = 48, Digit1, Digit2, Digit3, Digit4, Digit5, Digit6, Digit7, Digit8, Digit9,
    A = 65, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    F1 = 112, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F13 = 124, F14, F15, F16, F17, F18, F19, F20, F21, F22, F23, F24,
    Semicolon = 186, Equal, Comma, Minus, Period, Slash, Backtick,
    LeftBracket = 219, Backslash, RightBracket, Quote
}

[Flags]
public enum HotkeyModifiers { None = 0, Alt = 1, Ctrl = 2, Shift = 4, CtrlAlt = Ctrl | Alt }

public readonly record struct Hotkey(ShortcutKey Key, HotkeyModifiers Modifiers = HotkeyModifiers.CtrlAlt)
{
    public bool IsValid => Enum.IsDefined(Key) && (Modifiers & ~(HotkeyModifiers.CtrlAlt | HotkeyModifiers.Shift)) == 0 &&
        ((Modifiers & HotkeyModifiers.CtrlAlt) != 0 || Key is >= ShortcutKey.F1 and <= ShortcutKey.F24) &&
        !(Modifiers == HotkeyModifiers.Alt && Key == ShortcutKey.F4) &&
        !(Modifiers == HotkeyModifiers.Ctrl && Key == ShortcutKey.W) &&
        !(Modifiers == HotkeyModifiers.CtrlAlt && Key == ShortcutKey.Delete);

    public string KeyLabel => Key switch
    {
        >= ShortcutKey.Digit0 and <= ShortcutKey.Digit9 => ((char)Key).ToString(),
        ShortcutKey.Comma => ",", ShortcutKey.Period => ".", ShortcutKey.Minus => "-", ShortcutKey.Equal => "=",
        ShortcutKey.LeftBracket => "[", ShortcutKey.RightBracket => "]", ShortcutKey.Semicolon => ";",
        ShortcutKey.Slash => "/", ShortcutKey.Backslash => "\\", ShortcutKey.Quote => "'", ShortcutKey.Backtick => "`",
        _ => Key.ToString()
    };

    public override string ToString() =>
        (Modifiers.HasFlag(HotkeyModifiers.Ctrl) ? "Ctrl+" : "") +
        (Modifiers.HasFlag(HotkeyModifiers.Alt) ? "Alt+" : "") +
        (Modifiers.HasFlag(HotkeyModifiers.Shift) ? "Shift+" : "") + KeyLabel;

    public static bool TryParse(string? text, out Hotkey hotkey)
    {
        var parts = (text ?? "").Split('+');
        var modifiers = HotkeyModifiers.None;
        foreach (var part in parts[..^1])
            modifiers |= part switch { "Ctrl" => HotkeyModifiers.Ctrl, "Alt" => HotkeyModifiers.Alt,
                "Shift" => HotkeyModifiers.Shift, _ => (HotkeyModifiers)8 };
        hotkey = new(Enum.GetValues<ShortcutKey>().FirstOrDefault(k => new Hotkey(k).KeyLabel == parts[^1]), modifiers);
        return hotkey.IsValid && hotkey.ToString() == text;
    }
}

public enum StealthKey
{
    Answer, Corner, Nudge, Previous, Next, Scroll, Pin, ExtendPin, LessOpaque, MoreOpaque
}

/// <param name="Since">Layout version that introduced the command. See <see cref="Layout"/>.</param>
public sealed record ShortcutCommand(string Group, string Title, Hotkey Default, CaptAction? Action = null,
                                     StealthKey? Stealth = null, Hotkey? Fallback = null, int Since = 1)
{
    /// <summary>Saved with the settings, so a later version knows which defaults the user has never seen.</summary>
    public const int Layout = 8;
    // Until this layout Stealth Mode released the key of its own switch, so another command could use it there.
    internal const int StealthSwitchInBothModes = 6;

    public string Id => Action?.ToString() ?? Stealth!.Value.ToString();
    public bool NormalOnly => Action is CaptAction.ToggleWindow or CaptAction.Settings or CaptAction.SaveKey
        or CaptAction.Quit or CaptAction.ToggleTicker or CaptAction.SlowerTicker
        or CaptAction.FasterTicker;
    // The live transcript surfaces exist only in Stealth Mode. Normal mode shows phrases in the workspace.
    public bool StealthOnly => Stealth != null || Action is CaptAction.ToggleLiveTranscript or CaptAction.PreviousAnswer
        or CaptAction.NextAnswer or CaptAction.PickOutput;
    public bool InNormalMode => !StealthOnly;
    public bool InStealthMode => !NormalOnly;
    public bool SharesModeWith(ShortcutCommand other) =>
        (InNormalMode && other.InNormalMode) || (InStealthMode && other.InStealthMode);
    /// <summary>Runs when the keys go down and lasts until they are released.</summary>
    public bool IsHeld => Action == CaptAction.VoiceQuestion;
    public bool IsChord => Stealth is StealthKey.Answer or StealthKey.Corner or StealthKey.Nudge;

    public static readonly IReadOnlyList<ShortcutCommand> All =
    [
        Main("Приватность", CaptAction.HideContent, ShortcutKey.V),
        Main("Приватность", CaptAction.ToggleStealth, ShortcutKey.T),
        Main("Снимки и запись", CaptAction.CaptureRegion, ShortcutKey.R, ShortcutKey.E),
        Main("Снимки и запись", CaptAction.CaptureScreen, ShortcutKey.S, ShortcutKey.D),
        Main("Снимки и запись", CaptAction.RepeatRegion, ShortcutKey.R, shift: true, since: 8),
        Main("Снимки и запись", CaptAction.Send, ShortcutKey.Enter),
        Main("Снимки и запись", CaptAction.ToggleRecording, ShortcutKey.B),
        Main("Снимки и запись", CaptAction.SendTranscript, ShortcutKey.G),
        Main("Буфер и ИИ", CaptAction.TypeQuestion, ShortcutKey.Slash, since: 8),
        Main("Буфер и ИИ", CaptAction.SendRecent, ShortcutKey.Slash, shift: true, since: 8),
        Main("Буфер и ИИ", CaptAction.VoiceQuestion, ShortcutKey.Period, since: 8),
        Main("Буфер и ИИ", CaptAction.AttachClipboardText, ShortcutKey.I, since: 5),
        Main("Буфер и ИИ", CaptAction.TakeSelectedText, ShortcutKey.I, shift: true, since: 7),
        Main("Буфер и ИИ", CaptAction.RemoveLastAttachment, ShortcutKey.Backspace, since: 2),
        Main("Буфер и ИИ", CaptAction.ClearBuffer, ShortcutKey.Backspace, shift: true, since: 2),
        Main("Буфер и ИИ", CaptAction.CancelRequest, ShortcutKey.Q, since: 2),
        Main("Буфер и ИИ", CaptAction.RetryRequest, ShortcutKey.G, shift: true, since: 2),
        Main("Буфер и ИИ", CaptAction.PickFollowUp, ShortcutKey.W, since: 4),
        Main("Буфер и ИИ", CaptAction.FollowUp1, ShortcutKey.Digit1, since: 8),
        Main("Буфер и ИИ", CaptAction.FollowUp2, ShortcutKey.Digit2, since: 8),
        Main("Буфер и ИИ", CaptAction.FollowUp3, ShortcutKey.Digit3, since: 8),
        Main("Буфер и ИИ", CaptAction.FollowUp4, ShortcutKey.Digit4, since: 8),
        Main("Буфер и ИИ", CaptAction.ResetFollowUp, ShortcutKey.W, shift: true, since: 4),
        Main("Буфер и ИИ", CaptAction.ForgetDialog, ShortcutKey.M, shift: true, since: 8),
        Main("Буфер и ИИ", CaptAction.CopyAnswer, ShortcutKey.C, since: 2),
        Main("Быстрый выбор", CaptAction.PickProfile, ShortcutKey.F, since: 2),
        Main("Быстрый выбор", CaptAction.PickSource, ShortcutKey.B, shift: true, since: 2),
        Main("Быстрый выбор", CaptAction.PickInstruction, ShortcutKey.Y, since: 2),
        Main("Обычный режим", CaptAction.ToggleWindow, ShortcutKey.O),
        Main("Обычный режим", CaptAction.Settings, ShortcutKey.Comma),
        Main("Обычный режим", CaptAction.SaveKey, ShortcutKey.K),
        Main("Обычный режим", CaptAction.Quit, ShortcutKey.U),
        Main("Чтение ответа", CaptAction.ToggleAnswer, ShortcutKey.A, shift: true, since: 3),
        Main("Чтение ответа", CaptAction.ToggleTicker, ShortcutKey.M, since: 3),
        Main("Чтение ответа", CaptAction.SlowerTicker, ShortcutKey.Digit9, since: 3),
        Main("Чтение ответа", CaptAction.FasterTicker, ShortcutKey.Digit0, since: 3),
        Main("Stealth Mode · Расшифровка", CaptAction.ToggleLiveTranscript, ShortcutKey.N, since: 2),
        Main("Stealth Mode · Вывод", CaptAction.PreviousAnswer, ShortcutKey.PageUp, since: 3),
        Main("Stealth Mode · Вывод", CaptAction.NextAnswer, ShortcutKey.PageDown, since: 3),
        Main("Stealth Mode · Вывод", CaptAction.PickOutput, ShortcutKey.O, shift: true, since: 3),
        Line(StealthKey.Answer, "Показать или скрыть ответ, удерживать для просмотра", ShortcutKey.A),
        Line(StealthKey.Previous, "Предыдущая строка", ShortcutKey.K),
        Line(StealthKey.Next, "Следующая строка", ShortcutKey.J),
        Line(StealthKey.Pin, "Закрепить или открепить ответ", ShortcutKey.P),
        Line(StealthKey.ExtendPin, "Продлить закрепление", ShortcutKey.Semicolon),
        Line(StealthKey.Scroll, "Листать закреплённый ответ", ShortcutKey.L),
        Line(StealthKey.Corner, "Выбрать угол со стрелками", ShortcutKey.Z),
        Line(StealthKey.Nudge, "Сдвинуть строку со стрелками", ShortcutKey.X),
        Line(StealthKey.LessOpaque, "Уменьшить непрозрачность", ShortcutKey.LeftBracket),
        Line(StealthKey.MoreOpaque, "Увеличить непрозрачность", ShortcutKey.RightBracket)
    ];

    private static ShortcutCommand Main(string group, CaptAction action, ShortcutKey key, ShortcutKey? fallback = null,
                                        bool shift = false, int since = 1) =>
        new(group, action.Title(), new(key, shift ? HotkeyModifiers.CtrlAlt | HotkeyModifiers.Shift
            : HotkeyModifiers.CtrlAlt), Action: action, Fallback: fallback is { } f ? new(f) : null, Since: since);
    private static ShortcutCommand Line(StealthKey id, string title, ShortcutKey key) =>
        new("Stealth Mode · Строка ответа", title, new(key), Stealth: id);
    public static ShortcutCommand For(CaptAction action) => All.Single(c => c.Action == action);
    public static ShortcutCommand For(StealthKey key) => All.Single(c => c.Stealth == key);

    public IEnumerable<ShortcutKey> Directions => Stealth == StealthKey.Answer
        ? [ShortcutKey.Left, ShortcutKey.Down, ShortcutKey.Up, ShortcutKey.Right, ShortcutKey.H, ShortcutKey.L]
        : [ShortcutKey.Left, ShortcutKey.Down, ShortcutKey.Up, ShortcutKey.Right];
}

[JsonConverter(typeof(ShortcutMapConverter))]
public sealed class ShortcutMap
{
    private readonly Dictionary<ShortcutCommand, Hotkey?> _overrides = [];
    public bool Enabled { get; set; } = true;
    public Hotkey? this[ShortcutCommand command]
    {
        get => _overrides.TryGetValue(command, out var value) ? value : command.Default;
        set
        {
            if (value == command.Default) _overrides.Remove(command);
            else _overrides[command] = value;
        }
    }

    public ShortcutMap Copy()
    {
        var result = new ShortcutMap { Enabled = Enabled };
        foreach (var (command, key) in _overrides) result[command] = key;
        return result;
    }

    public Hotkey? Active(ShortcutCommand command) => Enabled || command.Action == CaptAction.HideContent ? this[command] : null;
    public string? Label(CaptAction action) => Active(ShortcutCommand.For(action))?.ToString();

    public string? Problem(ShortcutCommand command) => Problem(command, out _);

    public string? Problem(ShortcutCommand command, out ShortcutCommand? duplicate)
    {
        duplicate = null;
        if (this[command] is not { } key)
            return command.Action == CaptAction.HideContent ? "Назначьте клавиши для экстренного скрытия." : null;
        if (!key.IsValid) return "Сочетание не поддерживается. Используйте Ctrl или Alt либо клавишу F1–F11 или F13–F24.";
        if (command.IsChord && ((key.Modifiers & HotkeyModifiers.CtrlAlt) == 0 || command.Directions.Contains(key.Key)))
            return "Для удержания выберите Ctrl или Alt и клавишу, свободную от навигации.";
        foreach (var other in ShortcutCommand.All)
        {
            if (other == command || this[other] is not { } binding || !command.SharesModeWith(other)) continue;
            if (key == binding)
            {
                duplicate = other;
                return $"Уже назначено команде «{other.Title}» ({other.Group}).";
            }
            if (ConflictsWithDirection(command, key, other, binding) || ConflictsWithDirection(other, binding, command, key))
                return $"Конфликт с управлением стрелками или H/L при удержании. Проверьте «{other.Title}».";
        }
        return null;
    }

    private static bool ConflictsWithDirection(ShortcutCommand chord, Hotkey held, ShortcutCommand other, Hotkey binding) =>
        chord.IsChord && held.Modifiers == binding.Modifiers && chord.Directions.Contains(binding.Key) &&
        !(chord.Stealth == StealthKey.Answer && other.Stealth == StealthKey.Scroll && binding.Key == ShortcutKey.L);

    public Hotkey? Fallback(ShortcutCommand command) =>
        Active(command) == command.Default && command.Fallback is { } key &&
        !ShortcutCommand.All.Any(c => Active(c) == key) ? key : null;
}

public sealed class ShortcutMapConverter : JsonConverter<ShortcutMap>
{
    public override ShortcutMap Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return new();
        var result = new ShortcutMap { Enabled = !root.TryGetProperty("Enabled", out var enabled) || enabled.ValueKind != JsonValueKind.False };
        var layout = root.TryGetProperty("Layout", out var saved) && saved.TryGetInt32(out var number) ? number : 1;
        var stored = new HashSet<ShortcutCommand>();
        foreach (var command in ShortcutCommand.All)
        {
            if (!root.TryGetProperty(command.Id, out var value)) continue;
            stored.Add(command);
            if (value.ValueKind == JsonValueKind.Null) result[command] = null;
            else if (value.ValueKind == JsonValueKind.String && Hotkey.TryParse(value.GetString(), out var key)) result[command] = key;
        }
        // A command added after the saved layout gives its default up to a key the user already chose.
        foreach (var command in ShortcutCommand.All)
            if (command.Since > layout && !stored.Contains(command) && result.Problem(command) != null)
                result[command] = null;
        var stealthSwitch = ShortcutCommand.For(CaptAction.ToggleStealth);
        if (layout < ShortcutCommand.StealthSwitchInBothModes && result.Problem(stealthSwitch) != null)
            result[stealthSwitch] = null;
        return ShortcutCommand.All.Any(c => result.Problem(c) != null) ? new() : result;
    }

    public override void Write(Utf8JsonWriter writer, ShortcutMap value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteBoolean("Enabled", value.Enabled);
        writer.WriteNumber("Layout", ShortcutCommand.Layout);
        foreach (var command in ShortcutCommand.All)
            if (value[command] != command.Default) writer.WriteString(command.Id, value[command]?.ToString());
        writer.WriteEndObject();
    }
}
