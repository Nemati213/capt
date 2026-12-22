namespace Capt.Core;

/// <summary>Corner of the display that the Stealth answer line returns to. Port of StealthAnswerPanel.Corner.</summary>
public enum AnswerCorner { TopLeft, TopRight, BottomLeft, BottomRight }

/// <summary>
/// Position of the answer line in steps of 5% of its travel on the display.
/// X grows to the right, Y grows upwards, as on macOS.
/// </summary>
public readonly record struct AnswerPosition(int X, int Y)
{
    public const int Steps = 20;

    public static AnswerPosition For(AnswerCorner corner) => new(
        corner is AnswerCorner.TopLeft or AnswerCorner.BottomLeft ? 0 : Steps,
        corner is AnswerCorner.TopLeft or AnswerCorner.TopRight ? Steps : 0);

    public AnswerPosition Nudged(ShortcutDirection direction) => direction switch
    {
        ShortcutDirection.Left => this with { X = Math.Max(0, X - 1) },
        ShortcutDirection.Right => this with { X = Math.Min(Steps, X + 1) },
        ShortcutDirection.Up => this with { Y = Math.Min(Steps, Y + 1) },
        ShortcutDirection.Down => this with { Y = Math.Max(0, Y - 1) },
        _ => this
    };

    /// <summary>Top-left pixel of a panel of the given size inside <paramref name="area"/>.</summary>
    public (int X, int Y) Origin(PixelRect area, int width, int height) =>
        (area.X + (int)Math.Round((area.Width - width) * (double)X / Steps),
         // Screen pixels grow downwards, so Y = Steps is the top edge.
         area.Bottom - height - (int)Math.Round((area.Height - height) * (double)Y / Steps));
}

/// <summary>Where the answer line goes, saved in the settings. Port of the placement part of StealthAnswerPanel.</summary>
public static class AnswerPlacement
{
    public const double WidthDip = 260, HeightDip = 24, MarginDip = 12;

    public static AnswerCorner GlobalCorner(AppSettings settings) =>
        Enum.TryParse<AnswerCorner>(settings.AnswerOutput.Corner, ignoreCase: true, out var corner) &&
        Enum.IsDefined(corner)
            ? corner
            : AnswerCorner.BottomRight;

    /// <summary>The app's own position when it has one, otherwise the shared corner.</summary>
    public static AnswerPosition PositionFor(AppSettings settings, string appId) =>
        settings.AnswerOutput.AppPositions.TryGetValue(appId, out var saved) &&
        saved is [var x and >= 0 and <= AnswerPosition.Steps, var y and >= 0 and <= AnswerPosition.Steps]
            ? new AnswerPosition(x, y)
            : AnswerPosition.For(GlobalCorner(settings));

    /// <summary>Moves one axis of the shared corner and drops every app's own position.</summary>
    public static void SetGlobalCorner(ISettingsStore settings, ShortcutDirection direction)
    {
        var previous = GlobalCorner(settings.Current);
        var left = previous is AnswerCorner.TopLeft or AnswerCorner.BottomLeft;
        var top = previous is AnswerCorner.TopLeft or AnswerCorner.TopRight;
        switch (direction)
        {
            case ShortcutDirection.Left: left = true; break;
            case ShortcutDirection.Right: left = false; break;
            case ShortcutDirection.Up: top = true; break;
            case ShortcutDirection.Down: top = false; break;
        }
        var corner = top ? (left ? AnswerCorner.TopLeft : AnswerCorner.TopRight)
                         : (left ? AnswerCorner.BottomLeft : AnswerCorner.BottomRight);
        settings.Update(current =>
        {
            current.AnswerOutput.Corner = corner.ToString();
            current.AnswerOutput.AppPositions.Clear();
        });
    }

    /// <summary>Moves the line one step for the app in front and remembers it for that app.</summary>
    public static void Nudge(ISettingsStore settings, string appId, ShortcutDirection direction)
    {
        var position = PositionFor(settings.Current, appId).Nudged(direction);
        settings.Update(current => current.AnswerOutput.AppPositions[appId] = [position.X, position.Y]);
    }

    /// <summary>
    /// Frame of the line in the work area, in pixels, or null when the display is too small.
    /// <paramref name="scale"/> is the display's pixels per device-independent unit.
    /// </summary>
    public static PixelRect? Frame(PixelRect workArea, double scale, AnswerPosition position)
    {
        var margin = (int)Math.Round(MarginDip * scale);
        var available = new PixelRect(workArea.X + margin, workArea.Y + margin,
                                      workArea.Width - 2 * margin, workArea.Height - 2 * margin);
        var width = Math.Min((int)Math.Round(WidthDip * scale), available.Width);
        var height = (int)Math.Round(HeightDip * scale);
        if (width <= 20 * scale || available.Height < height) return null;
        var (x, y) = position.Origin(available, width, height);
        return new PixelRect(x, y, width, height);
    }

    /// <summary>
    /// Whether a window covers the whole display. <paramref name="windowsFrontToBack"/> holds ordinary app windows
    /// in z-order. Small windows floating over a full-screen app are skipped. Port of hasFullScreenWindow.
    /// </summary>
    public static bool HasFullScreenWindow(IEnumerable<PixelRect> windowsFrontToBack, PixelRect display)
    {
        var displayArea = (long)display.Width * display.Height;
        foreach (var window in windowsFrontToBack)
        {
            var overlap = CaptureGeometry.Intersect(window, display);
            if (overlap.IsEmpty || (long)overlap.Width * overlap.Height * 4 < displayArea) continue;
            return window.X - 2 <= display.X && window.Y - 2 <= display.Y &&
                   window.Right + 2 >= display.Right && window.Bottom + 2 >= display.Bottom;
        }
        return false;
    }
}

/// <summary>Text colours of the answer line, picked once from the background under it. Port of AnswerPalette.</summary>
public enum AnswerPalette { Dark, Light, DarkOnLight, LightOnDark }

public static class AnswerPalettes
{
    public const int SampleWidth = 80, SampleHeight = 8;

    /// <summary>Chooses colours for a sample of 32-bit BGRA pixels.</summary>
    public static AnswerPalette FromBgra(ReadOnlySpan<byte> pixels)
    {
        var count = pixels.Length / 4;
        if (count == 0) return AnswerPalette.LightOnDark;
        var brightness = new int[count];
        for (var index = 0; index < count; index++)
        {
            var i = index * 4;
            brightness[index] = (21 * pixels[i + 2] + 72 * pixels[i + 1] + 7 * pixels[i]) / 100;
        }
        Array.Sort(brightness);
        var busy = brightness[count * 9 / 10] - brightness[count / 10] > 60;
        var lightBackground = brightness[count / 2] >= 115;
        return lightBackground ? (busy ? AnswerPalette.DarkOnLight : AnswerPalette.Dark)
                               : (busy ? AnswerPalette.LightOnDark : AnswerPalette.Light);
    }

    /// <summary>Grey level of the text, 0–255.</summary>
    public static byte Foreground(this AnswerPalette palette) =>
        palette is AnswerPalette.Dark or AnswerPalette.DarkOnLight ? (byte)41 : (byte)222;

    /// <summary>Grey level and alpha of the plate behind the text, or null for none.</summary>
    public static (byte Grey, byte Alpha)? Background(this AnswerPalette palette) => palette switch
    {
        AnswerPalette.DarkOnLight => (240, 209),
        AnswerPalette.LightOnDark => (31, 209),
        _ => null
    };
}

public static class AnswerLines
{
    /// <summary>
    /// Wraps the answer into lines no wider than <paramref name="maxWidth"/>, measured by <paramref name="measure"/>.
    /// Blank lines are dropped, like the line fragments the macOS view skips.
    /// </summary>
    public static List<string> Wrap(string text, double maxWidth, Func<string, double> measure)
    {
        var lines = new List<string>();
        foreach (var paragraph in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = "";
            foreach (var word in SplitKeepingSpaces(paragraph))
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    var candidate = line + word;
                    if (measure(candidate.TrimEnd()) <= maxWidth)
                    {
                        line = candidate;
                        continue;
                    }
                    Add(lines, line);
                    line = "";
                }
                line += word;
                var trimmed = line.TrimEnd();
                if (trimmed.Length > 1 && measure(trimmed) > maxWidth)
                    line = SplitWideWord(lines, line, maxWidth, measure);
            }
            Add(lines, line);
        }
        return lines;
    }

    // Search for a fitting prefix of a URL or code token without measuring each character in turn.
    private static string SplitWideWord(List<string> lines, string word, double width, Func<string, double> measure)
    {
        var trimmed = word.TrimEnd();
        var offsets = System.Globalization.StringInfo.ParseCombiningCharacters(trimmed);
        var start = 0;
        while (start + 1 < offsets.Length)
        {
            // Always consume one grapheme, even if it is wider than the available space.
            var fit = start + 1;
            var end = Math.Min(start + 16, offsets.Length);
            bool Fits(int stop) => measure(trimmed[offsets[start]..(stop == offsets.Length
                ? trimmed.Length : offsets[stop])]) <= width;

            while (Fits(end))
            {
                if (end == offsets.Length) return word[offsets[start]..];
                fit = end;
                end = Math.Min(offsets.Length, end + (end - start));
            }
            while (end - fit > 1)
            {
                var mid = fit + (end - fit) / 2;
                if (Fits(mid)) fit = mid;
                else end = mid;
            }
            Add(lines, word[offsets[start]..offsets[fit]]);
            start = fit;
        }
        return word[offsets[start]..];
    }

    private static IEnumerable<string> SplitKeepingSpaces(string paragraph)
    {
        var start = 0;
        for (var index = 1; index <= paragraph.Length; index++)
        {
            // A word ends after its trailing spaces.
            if (index == paragraph.Length || (char.IsWhiteSpace(paragraph[index - 1]) && !char.IsWhiteSpace(paragraph[index])))
            {
                yield return paragraph[start..index];
                start = index;
            }
        }
    }

    private static void Add(List<string> lines, string line)
    {
        var trimmed = line.TrimEnd();
        if (!string.IsNullOrWhiteSpace(trimmed)) lines.Add(trimmed);
    }
}

/// <summary>The window that shows one line of the answer. Implemented with WPF and Win32 in the app.</summary>
public interface IAnswerLineView
{
    /// <summary>
    /// Places the line on the display under the pointer for the app in front, picks its colours from the background
    /// and lays the answer out. Returns the lines, or null when the line may not appear now
    /// (no room, or a full-screen window with the matching setting). Called while the line is hidden.
    /// </summary>
    IReadOnlyList<string>? Prepare(string answer);

    /// <summary>Shows <paramref name="line"/> of the prepared answer with the text opacity (0.1–1).</summary>
    void Show(string line, double opacity);

    void Hide();

    /// <summary>
    /// Lays out a longer version of the shown answer in the place and colours chosen by the last
    /// <see cref="Prepare"/>. Called while the line is visible, so it must not sample the background again.
    /// </summary>
    IReadOnlyList<string> Relayout(string answer) => Prepare(answer) ?? [];
}

/// <summary>
/// Stealth answer line: held preview, pinning, paging and automatic scrolling. Port of StealthAnswerPanel.
/// All members are used from the UI thread.
/// </summary>
public sealed class StealthAnswerLine
{
    public static readonly TimeSpan PinDuration = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan PinExtension = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ScrollStep = TimeSpan.FromSeconds(2);
    private const int OpacitySteps = 10;

    private readonly IAnswerLineView _view;
    private readonly ISettingsStore _settings;
    private readonly TimeSpan _pinDuration, _pinExtension;
    private readonly TimeSpan? _scrollStep;
    private TimeSpan PageInterval => _scrollStep ?? (_settings.Current.AnswerOutput is
        { Destination: TextDestination.CursorCard } output ? TimeSpan.FromSeconds(output.CursorPageSeconds) : ScrollStep);
    private IReadOnlyList<string> _lines = [];
    private string? _answer;
    private int _line;
    private bool _isPreviewHeld;
    private CancellationTokenSource? _pin;
    private long _pinDeadline;
    private CancellationTokenSource? _scroll;
    private bool _growing;
    private bool _open;

    public StealthAnswerLine(IAnswerLineView view, ISettingsStore settings, TimeSpan? pinDuration = null,
                             TimeSpan? pinExtension = null, TimeSpan? scrollStep = null)
    {
        _view = view;
        _settings = settings;
        _pinDuration = pinDuration ?? PinDuration;
        _pinExtension = pinExtension ?? PinExtension;
        _scrollStep = scrollStep;
    }

    /// <summary>Raised with true when the line gets pinned and false when the pin ends.</summary>
    public event Action<bool>? PinChanged;

    public bool IsPinned => _open || _pin is not null;
    public bool IsVisible => _isPreviewHeld || IsPinned;
    public int CurrentLine => _line;
    public bool IsScrolling => _scroll is not null;
    /// <summary>The line shows an answer that is still being generated and waits on its last line for more.</summary>
    public bool IsGrowing => _growing;

    public int OpacityStep => _settings.Current.AnswerOutput.OpacityStep();

    private double Opacity => OpacityStep / (double)OpacitySteps;

    public bool BeginPreview(string answer)
    {
        _isPreviewHeld = IsPinned || Show(answer);
        return _isPreviewHeld;
    }

    public void EndPreview()
    {
        _isPreviewHeld = false;
        if (!IsPinned) _view.Hide();
    }

    // A profile output lives until the router closes it. Only the legacy pin uses a deadline.
    public bool Open(string answer, bool growing, bool automatic)
    {
        Dismiss();
        if (!Show(answer)) return false;
        _open = true;
        _growing = growing;
        PinChanged?.Invoke(true);
        if (automatic) StartScrolling();
        return true;
    }

    public void TogglePin(string answer)
    {
        if (IsPinned)
        {
            EndPin();
            return;
        }
        if (!_isPreviewHeld && !Show(answer)) return;
        var pin = new CancellationTokenSource();
        _pin = pin;
        _pinDeadline = Environment.TickCount64 + (long)_pinDuration.TotalMilliseconds;
        _ = RunPinAsync(pin);
        PinChanged?.Invoke(true);
    }

    public void ExtendPin()
    {
        if (IsPinned) _pinDeadline += (long)_pinExtension.TotalMilliseconds;
    }

    /// <summary>
    /// Start a new answer at the first line and allow enough time for a complete pass.
    /// With <paramref name="growing"/> the answer is still being generated: see <see cref="Grow"/>.
    /// </summary>
    public void Play(string answer, bool growing = false)
    {
        Dismiss();
        _line = 0;
        TogglePin(answer);
        if (!IsPinned) return;
        _growing = growing;
        ExtendForPass(growing);
        StartScrolling();
    }

    /// <summary>
    /// Continues the growing answer with more text. The current line keeps its place. A line that was dismissed
    /// or switched to another answer ignores the rest of the stream, and the finished answer then plays anew.
    /// </summary>
    public void Grow(string answer, bool finished)
    {
        if (!IsPinned || !_growing)
        {
            if (finished) Play(answer);
            return;
        }
        if (_view.Relayout(answer) is not { Count: > 0 } lines) return;
        var shown = _lines.Count > 0 ? _lines[_line] : null;
        _answer = answer;
        _lines = lines;
        _line = Math.Clamp(_line, 0, lines.Count - 1);
        if (lines[_line] != shown) _view.Show(lines[_line], Opacity);
        _growing = !finished;
        ExtendForPass(_growing);
        StartScrolling();
    }

    // A growing answer may pause between parts, so it keeps the line for the usual pin time beyond the pass.
    private void ExtendForPass(bool growing) =>
        _pinDeadline = Math.Max(_pinDeadline, Environment.TickCount64 +
            (long)(PageInterval.TotalMilliseconds * (_lines.Count - _line + 1)) +
            (growing ? (long)_pinDuration.TotalMilliseconds : 0));

    public void StartScrolling()
    {
        if (!IsPinned || _scroll is not null || _lines.Count < 2) return;
        var scroll = new CancellationTokenSource();
        _scroll = scroll;
        _ = RunScrollAsync(scroll);
    }

    public void Page(ShortcutDirection direction)
    {
        if (!IsVisible) return;
        SetLine(_line + direction.PageDelta());
    }

    /// <summary>Hides the line and ends the pin, for app switches, display changes and captures.</summary>
    public void Dismiss()
    {
        _isPreviewHeld = false;
        EndPin();
    }

    public void AdjustOpacity(int steps)
    {
        var updated = Math.Clamp(OpacityStep + steps, 1, OpacitySteps);
        _settings.Update(settings => settings.AnswerOutput.SetOpacity(updated));
        if (IsVisible && _lines.Count > 0) _view.Show(_lines[_line], Opacity);
    }

    private bool Show(string answer)
    {
        if (_view.Prepare(answer) is not { Count: > 0 } lines) return false;
        // The reading position survives between showings of the same answer.
        if (_answer != answer) _line = 0;
        _answer = answer;
        _lines = lines;
        _line = Math.Clamp(_line, 0, lines.Count - 1);
        _view.Show(lines[_line], Opacity);
        return true;
    }

    private void SetLine(int line)
    {
        if (_lines.Count == 0) return;
        _line = Math.Clamp(line, 0, _lines.Count - 1);
        _view.Show(_lines[_line], Opacity);
    }

    private void EndPin()
    {
        _growing = false;
        if (IsPinned)
        {
            _open = false;
            _pin?.Cancel();
            _pin = null;
            PinChanged?.Invoke(false);
        }
        _scroll?.Cancel();
        _scroll = null;
        if (!_isPreviewHeld) _view.Hide();
    }

    private async Task RunPinAsync(CancellationTokenSource pin)
    {
        while (!pin.IsCancellationRequested)
        {
            var remaining = _pinDeadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                if (_pin == pin) EndPin();
                return;
            }
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(remaining), pin.Token);
            }
            catch (TaskCanceledException)
            {
                return;
            }
        }
    }

    private async Task RunScrollAsync(CancellationTokenSource scroll)
    {
        while (true)
        {
            try
            {
                await Task.Delay(PageInterval, scroll.Token);
            }
            catch (TaskCanceledException)
            {
                return;
            }
            if (scroll.IsCancellationRequested || _scroll != scroll) return;
            // A growing answer waits on its last line. The first line marks the end of one automatic pass.
            if (_line == _lines.Count - 1 && _growing) continue;
            if (_line == _lines.Count - 1)
            {
                SetLine(0);
                _scroll = null;
                return;
            }
            SetLine(_line + 1);
        }
    }
}
