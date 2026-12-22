using Capt.Core;

namespace Capt.Core.Tests;

public class StealthAnswerTests
{
    private sealed class FakeView : IAnswerLineView
    {
        public bool CanShow { get; set; } = true;
        public int Prepares { get; private set; }
        public string? Visible { get; private set; }
        public double Opacity { get; private set; }

        public IReadOnlyList<string>? Prepare(string answer)
        {
            Prepares++;
            return CanShow ? answer.Split(' ') : null;
        }

        public void Show(string line, double opacity)
        {
            Visible = line;
            Opacity = opacity;
        }

        public void Hide() => Visible = null;
    }

    private static (StealthAnswerLine Line, FakeView View, MemorySettingsStore Settings) Create(
        TimeSpan? pin = null, TimeSpan? extension = null, TimeSpan? scroll = null)
    {
        var view = new FakeView();
        var settings = new MemorySettingsStore();
        return (new StealthAnswerLine(view, settings, pin, extension, scroll), view, settings);
    }

    [Fact]
    public void CursorOpacityHotkeysOnlyChangeTheCursorText()
    {
        var (line, view, settings) = Create();
        var output = settings.Current.AnswerOutput;
        output.TextOpacity = 7;
        output.Destination = TextDestination.CursorCard;
        Assert.True(line.Open("answer", growing: false, automatic: false));
        line.AdjustOpacity(-2);
        Assert.Equal(0.5, view.Opacity);
        Assert.Equal(5, output.CursorOpacity);
        Assert.Equal(7, output.TextOpacity);
        line.Dismiss();
    }

    [Fact]
    public void WrappingMeasuresFittingWordsOnce()
    {
        var calls = 0;
        var input = string.Join(" ", Enumerable.Repeat("код", 100));
        var lines = AnswerLines.Wrap(input, 500, text => { calls++; return text.Length; });
        Assert.Equal(input, Assert.Single(lines));
        Assert.Equal(100, calls);
    }

    [Fact]
    public void LongCodeAndUrlsWrapAtGraphemeBoundariesWithBoundedMeasurements()
    {
        var calls = 0;
        var url = "https://example.test/" + new string('a', 2000);
        var lines = AnswerLines.Wrap(url, 36, text => { calls++; return text.Length; });
        Assert.Equal(url, string.Concat(lines));
        Assert.All(lines.SkipLast(1), line => Assert.Equal(36, line.Length));
        Assert.True(calls < 600);
        Assert.Equal(["a", "🌿", "е\u0301", "b"], AnswerLines.Wrap("a🌿е\u0301b", 1, text => text.Length));
        Assert.Equal(["123", "45", "ab"], AnswerLines.Wrap("12345 ab", 3, text => text.Length));
    }

    [Fact]
    public async Task GrowingAnswerWaitsOnItsLastLineAndContinuesFromThere()
    {
        var (line, view, _) = Create(scroll: TimeSpan.FromMilliseconds(30));

        line.Play("один два", growing: true);
        Assert.True(line.IsGrowing);
        await WaitUntil(() => view.Visible == "два");
        await Task.Delay(120);
        // A finished answer would wrap to its first line. A growing one waits for more text.
        Assert.Equal("два", view.Visible);
        Assert.True(line.IsScrolling);

        var prepares = view.Prepares;
        line.Grow("один два три", finished: false);
        await WaitUntil(() => view.Visible == "три");
        Assert.Equal(prepares + 1, view.Prepares);
        line.Grow("один два три четыре", finished: true);
        Assert.False(line.IsGrowing);
        await WaitUntil(() => !line.IsScrolling);
        Assert.Equal("один", view.Visible);
        Assert.True(line.IsPinned);
    }

    [Fact]
    public void DismissedOrReplacedGrowingAnswerIgnoresTheRestOfTheStream()
    {
        var (line, view, _) = Create();

        line.Play("начало ответа", growing: true);
        line.Dismiss();
        line.Grow("начало ответа дальше", finished: false);
        Assert.Null(view.Visible);
        line.Grow("начало ответа дальше конец", finished: true);
        Assert.Equal("начало", view.Visible);
        Assert.False(line.IsGrowing);

        line.Play("поток", growing: true);
        line.Play("старый ответ");
        line.Grow("поток растёт", finished: false);
        Assert.Equal("старый", view.Visible);
    }

    [Fact]
    public void HeldPreviewShowsPagesAndHides()
    {
        var (line, view, _) = Create();
        Assert.True(line.BeginPreview("один два три"));
        Assert.Equal("один", view.Visible);
        line.Page(ShortcutDirection.Down);
        line.Page(ShortcutDirection.Right);
        line.Page(ShortcutDirection.Right); // Stops at the last line.
        Assert.Equal("три", view.Visible);
        line.Page(ShortcutDirection.Up);
        Assert.Equal("два", view.Visible);
        line.EndPreview();
        Assert.Null(view.Visible);

        // Paging while hidden does nothing, and the same answer reopens on the same line.
        line.Page(ShortcutDirection.Down);
        Assert.True(line.BeginPreview("один два три"));
        Assert.Equal("два", view.Visible);
        line.EndPreview();
        Assert.True(line.BeginPreview("новый ответ"));
        Assert.Equal("новый", view.Visible);
    }

    [Fact]
    public void PreviewFailsWhenTheViewRefuses()
    {
        var (line, view, _) = Create();
        view.CanShow = false;
        Assert.False(line.BeginPreview("ответ"));
        line.TogglePin("ответ");
        Assert.False(line.IsPinned);
        Assert.Null(view.Visible);
    }

    [Fact]
    public async Task PinOutlivesTheHoldAndEnds()
    {
        var (line, view, _) = Create(pin: TimeSpan.FromMilliseconds(150));
        var pins = new List<bool>();
        line.PinChanged += pins.Add;

        line.BeginPreview("а б");
        line.TogglePin("а б");
        Assert.Equal(1, view.Prepares); // Pinning a held line does not lay it out again.
        line.EndPreview();
        Assert.Equal("а", view.Visible);
        line.Page(ShortcutDirection.Down);
        Assert.Equal("б", view.Visible);

        await WaitUntil(() => !line.IsPinned);
        Assert.Null(view.Visible);
        Assert.Equal([true, false], pins);
    }

    [Fact]
    public async Task ExtendingKeepsThePin()
    {
        var (line, _, _) = Create(pin: TimeSpan.FromMilliseconds(100), extension: TimeSpan.FromMilliseconds(300));
        line.TogglePin("а");
        line.ExtendPin();
        await Task.Delay(200);
        Assert.True(line.IsPinned);
        await WaitUntil(() => !line.IsPinned);
    }

    [Fact]
    public void SecondPinPressUnpinsAndDismissHides()
    {
        var (line, view, _) = Create();
        line.TogglePin("а");
        Assert.True(line.IsPinned);
        line.TogglePin("а");
        Assert.False(line.IsPinned);
        Assert.Null(view.Visible);

        line.BeginPreview("а");
        line.TogglePin("а");
        line.Dismiss();
        Assert.False(line.IsVisible);
        Assert.Null(view.Visible);
    }

    [Fact]
    public async Task ScrollingMakesOnePassAndStopsOnTheFirstLine()
    {
        var (line, view, _) = Create(scroll: TimeSpan.FromMilliseconds(30));
        var shown = new List<string?>();
        line.TogglePin("а б в");
        line.StartScrolling();
        Assert.True(line.IsScrolling);
        await WaitUntil(() => !line.IsScrolling);
        Assert.Equal("а", view.Visible);
        Assert.True(line.IsPinned);

        // Scrolling needs a pin and more than one line.
        line.TogglePin("а б в");
        line.StartScrolling();
        Assert.False(line.IsScrolling);
    }

    [Fact]
    public async Task AutomaticPlaybackHasTimeForLongerAnswers()
    {
        var (line, view, _) = Create(pin: TimeSpan.FromMilliseconds(50), scroll: TimeSpan.FromMilliseconds(40));
        line.Play("раз два три четыре пять");
        Assert.Equal("раз", view.Visible);
        await WaitUntil(() => line.CurrentLine >= 3);
        Assert.True(line.IsPinned);
        line.Dismiss();
        Assert.False(line.IsScrolling);
    }

    [Fact]
    public void OpacityIsClampedAndSaved()
    {
        var (line, view, settings) = Create();
        line.BeginPreview("а");
        Assert.Equal(1.0, view.Opacity);
        line.AdjustOpacity(-3);
        Assert.Equal(0.7, view.Opacity, 3);
        line.AdjustOpacity(-20);
        Assert.Equal(1, settings.Current.AnswerOutput.TextOpacity);
        line.AdjustOpacity(30);
        Assert.Equal(10, settings.Current.AnswerOutput.TextOpacity);
    }

    [Fact]
    public void CornerAndNudgePositions()
    {
        var settings = new MemorySettingsStore();
        Assert.Equal(new AnswerPosition(20, 0), AnswerPlacement.PositionFor(settings.Current, "app.exe"));

        AnswerPlacement.Nudge(settings, "app.exe", ShortcutDirection.Up);
        AnswerPlacement.Nudge(settings, "APP.EXE", ShortcutDirection.Right); // Already at the right edge.
        Assert.Equal(new AnswerPosition(20, 1), AnswerPlacement.PositionFor(settings.Current, "app.exe"));
        Assert.Equal(new AnswerPosition(20, 0), AnswerPlacement.PositionFor(settings.Current, "other.exe"));

        AnswerPlacement.SetGlobalCorner(settings, ShortcutDirection.Left);
        AnswerPlacement.SetGlobalCorner(settings, ShortcutDirection.Up);
        Assert.Equal(AnswerCorner.TopLeft, AnswerPlacement.GlobalCorner(settings.Current));
        Assert.Empty(settings.Current.AnswerOutput.AppPositions);
        Assert.Equal(new AnswerPosition(0, 20), AnswerPlacement.PositionFor(settings.Current, "app.exe"));

        settings.Current.AnswerOutput.AppPositions["bad.exe"] = [99, 1];
        settings.Current.AnswerOutput.Corner = "nonsense";
        Assert.Equal(new AnswerPosition(20, 0), AnswerPlacement.PositionFor(settings.Current, "bad.exe"));
    }

    [Fact]
    public void FrameStaysInsideTheWorkArea()
    {
        var work = new PixelRect(1920, 0, 1920, 1040);
        // Bottom right at 150%: 390×36 px with an 18 px margin.
        Assert.Equal(new PixelRect(1920 + 1920 - 18 - 390, 1040 - 18 - 36, 390, 36),
                     AnswerPlacement.Frame(work, 1.5, AnswerPosition.For(AnswerCorner.BottomRight)));
        Assert.Equal(new PixelRect(1932, 12, 260, 24),
                     AnswerPlacement.Frame(work, 1, AnswerPosition.For(AnswerCorner.TopLeft)));
        // Halfway on both axes.
        Assert.Equal(new PixelRect(1932 + 818, 1028 - 24 - 496, 260, 24),
                     AnswerPlacement.Frame(work, 1, new AnswerPosition(10, 10)));
        // A narrow display shrinks the line; a tiny one has no room.
        Assert.Equal(200, AnswerPlacement.Frame(new PixelRect(0, 0, 224, 100), 1, default)!.Value.Width);
        Assert.Null(AnswerPlacement.Frame(new PixelRect(0, 0, 40, 100), 1, default));
    }

    [Fact]
    public void FullScreenDetection()
    {
        var display = new PixelRect(0, 0, 1920, 1080);
        Assert.True(AnswerPlacement.HasFullScreenWindow([new PixelRect(-1, -1, 1922, 1082)], display));
        // A maximised window leaves the taskbar visible.
        Assert.False(AnswerPlacement.HasFullScreenWindow([new PixelRect(0, 0, 1920, 1032)], display));
        // A small floating window in front is skipped.
        Assert.True(AnswerPlacement.HasFullScreenWindow([new PixelRect(100, 100, 300, 200), display], display));
        // A big normal window in front decides.
        Assert.False(AnswerPlacement.HasFullScreenWindow([new PixelRect(0, 0, 1200, 900), display], display));
        // Windows on another display do not count.
        Assert.False(AnswerPlacement.HasFullScreenWindow([new PixelRect(1920, 0, 1920, 1080)], display));
    }

    [Fact]
    public void PaletteFollowsTheBackground()
    {
        Assert.Equal(AnswerPalette.Dark, AnswerPalettes.FromBgra(Fill(240, 240)));
        Assert.Equal(AnswerPalette.Light, AnswerPalettes.FromBgra(Fill(20, 20)));
        Assert.Equal(AnswerPalette.DarkOnLight, AnswerPalettes.FromBgra(Fill(250, 120)));
        Assert.Equal(AnswerPalette.LightOnDark, AnswerPalettes.FromBgra(Fill(10, 100)));
        Assert.Equal(AnswerPalette.LightOnDark, AnswerPalettes.FromBgra([]));
        Assert.Null(AnswerPalette.Dark.Background());
        Assert.NotNull(AnswerPalette.LightOnDark.Background());
        Assert.True(AnswerPalette.Light.Foreground() > AnswerPalette.Dark.Foreground());
    }

    [Fact]
    public void WrapBreaksAtSpacesAndDropsBlankLines()
    {
        static double Measure(string text) => text.Length;

        Assert.Equal(["один два", "три", "четыре"], AnswerLines.Wrap("один два три\n\n  \nчетыре", 8, Measure));
        Assert.Equal(["abcde", "fghij", "k end"], AnswerLines.Wrap("abcdefghijk end", 5, Measure));
        Assert.Equal(["a", "b"], AnswerLines.Wrap("a\r\nb", 5, Measure));
        Assert.Empty(AnswerLines.Wrap("   ", 5, Measure));
    }

    // Half the pixels at one brightness, half at the other.
    private static byte[] Fill(byte first, byte second)
    {
        var pixels = new byte[AnswerPalettes.SampleWidth * AnswerPalettes.SampleHeight * 4];
        for (var index = 0; index < pixels.Length / 4; index++)
        {
            var value = index % 2 == 0 ? first : second;
            pixels[index * 4] = pixels[index * 4 + 1] = pixels[index * 4 + 2] = value;
            pixels[index * 4 + 3] = 255;
        }
        return pixels;
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++) await Task.Delay(20);
        Assert.True(condition());
    }
}
