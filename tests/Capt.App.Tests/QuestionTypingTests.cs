using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Capt.App.Platform;
using Capt.App.UI;
using Capt.Core;

namespace Capt.App.Tests;

/// <summary>When the typing starts, ends and shows its text. The keyboard and the screen are replaced.</summary>
public class QuestionTypingTests
{
    private sealed class FakeKeyboard : ITypingKeyboard
    {
        public Action<TypedInput>? Receive;
        public bool Works = true;
        public int Starts;
        public TypingPause Pause { get; set; }
        public bool Suspended { get; set; }
        public bool Start(Action<TypedInput> receive)
        {
            Starts++;
            if (Works) Receive = receive;
            return Works;
        }
        public void Stop() => Receive = null;
        public void Dispose() => Stop();
        public void Type(string text) => Receive!(new(TypedEdit.Text, text));
    }

    private sealed class FakeView : ITypedQuestionView
    {
        public string? Problem, Text, Notice;
        public bool Visible;
        public bool ShowsText { get; set; } = true;
        public string? Show(string? text, string? notice)
        {
            if (Problem is not null) return Problem;
            (Text, Notice, Visible) = (text, notice, true);
            return null;
        }
        public bool Follow() => Visible;
        public void Hide() => (Visible, Text) = (false, null);
        public void Dispose() => Hide();
    }

    private sealed class Rig
    {
        public readonly FakeKeyboard Keyboard = new();
        public readonly FakeView View = new();
        public readonly List<(string Reason, bool Error)> Ended = [];
        public readonly QuestionTyping Typing;
        public long Now;

        public Rig()
        {
            Typing = new(Keyboard, View, () => Now);
            Typing.Ended += (reason, error) => Ended.Add((reason, error));
        }
    }

    [Fact]
    public Task TypedTextIsShownAndHandedOverOnce() => UiThread.Run(() =>
    {
        var rig = new Rig();
        Assert.Null(rig.Typing.Start());
        Assert.Equal("", rig.View.Text);
        rig.Keyboard.Type("Чтоо");
        rig.Keyboard.Receive!(new(TypedEdit.Erase));
        rig.Keyboard.Receive!(new(TypedEdit.NewLine));
        rig.Keyboard.Type("это?");
        Assert.Equal("Что\nэто?", rig.View.Text);
        Assert.Equal("Что\nэто?", rig.Typing.Finish());
        Assert.False(rig.Typing.IsActive);
        Assert.False(rig.View.Visible);
        Assert.Null(rig.Keyboard.Receive);
        Assert.Null(rig.Typing.Finish());
        Assert.Empty(rig.Ended);
        // The next question starts empty.
        Assert.Null(rig.Typing.Start());
        Assert.Equal("", rig.View.Text);
        Assert.Null(rig.Typing.Finish());
        return Task.CompletedTask;
    });

    [Fact]
    public Task KeyboardIsNeverTakenWhenTheTextCannotBeShown() => UiThread.Run(() =>
    {
        var rig = new Rig();
        rig.View.Problem = TypedQuestionView.Unprotected;
        Assert.Equal(TypedQuestionView.Unprotected, rig.Typing.Start());
        Assert.Equal(0, rig.Keyboard.Starts);
        rig.View.Problem = null;
        rig.Keyboard.Pause = TypingPause.HigherRights;
        Assert.Equal(QuestionTyping.NoRights, rig.Typing.Start());
        Assert.Equal(0, rig.Keyboard.Starts);
        rig.Keyboard.Pause = TypingPause.OwnWindow;
        rig.Keyboard.Works = false;
        Assert.Equal(QuestionTyping.NoHook, rig.Typing.Start());
        Assert.False(rig.View.Visible);
        Assert.False(rig.Typing.IsActive);
        return Task.CompletedTask;
    });

    [Fact]
    public Task EveryOtherEndDropsTheTextWithoutQuotingIt() => UiThread.Run(() =>
    {
        void Check(Action<Rig> end, string? reason, bool error)
        {
            var rig = new Rig();
            Assert.Null(rig.Typing.Start());
            rig.Keyboard.Type("секрет");
            end(rig);
            Assert.False(rig.Typing.IsActive);
            Assert.Null(rig.Keyboard.Receive);
            Assert.False(rig.View.Visible);
            Assert.Null(rig.Typing.Finish());
            Assert.Equal(reason is null ? [] : [(reason, error)], rig.Ended);
            Assert.All(rig.Ended, e => Assert.DoesNotContain("секрет", e.Reason));
        }
        Check(rig => rig.Typing.Cancel(), null, false); // Emergency hide, lock and quit.
        Check(rig => rig.Keyboard.Receive!(new(TypedEdit.Cancel)), QuestionTyping.Cancelled, false);
        Check(rig => { rig.Now += 60_000; rig.Typing.Watch(); }, QuestionTyping.Idle, true);
        Check(rig => { rig.View.Visible = false; rig.Typing.Watch(); }, QuestionTyping.Lost, true);
        Check(rig => { rig.View.Problem = "нет защиты"; rig.Keyboard.Type("ещё"); }, QuestionTyping.Lost, true);
        return Task.CompletedTask;
    });

    [Fact]
    public Task PauseIsVisibleAndKeysRestartTheIdleTime() => UiThread.Run(() =>
    {
        var rig = new Rig();
        Assert.Null(rig.Typing.Start());
        rig.Now = 50_000;
        rig.Keyboard.Type("а");
        rig.Now = 100_000;
        rig.Typing.Watch();
        Assert.True(rig.Typing.IsActive);
        rig.Keyboard.Pause = TypingPause.HigherRights;
        rig.Now += 200;
        rig.Typing.Watch();
        Assert.Equal((QuestionTyping.HigherRightsNotice, "а"), (rig.View.Notice, rig.View.Text));
        rig.Keyboard.Pause = TypingPause.OwnWindow;
        rig.Now += 200;
        rig.Typing.Watch();
        Assert.Equal(QuestionTyping.OwnWindowNotice, rig.View.Notice);
        rig.Keyboard.Pause = TypingPause.None;
        rig.Now += 200;
        rig.Typing.Watch();
        Assert.Null(rig.View.Notice);
        rig.Typing.Cancel();
        return Task.CompletedTask;
    });

    [Fact]
    public Task SpokenTextJoinsTheTypedQuestion() => UiThread.Run(() =>
    {
        var rig = new Rig();
        rig.Typing.Status = "Слушаю";
        rig.Typing.Insert("рано");
        Assert.Null(rig.View.Text);
        Assert.Null(rig.Typing.Start());
        rig.Typing.Insert("Почему");
        rig.Typing.Insert("граф");
        rig.Now = 59_000;
        rig.Typing.Status = "Слушаю";
        Assert.Equal(("Почему граф", "Слушаю"), (rig.View.Text, rig.View.Notice));
        rig.Now = 200_000;
        rig.Typing.Watch();
        Assert.True(rig.Typing.IsActive);
        var voice = new VoiceStatus(rig.Typing, new FakeView());
        Assert.False(voice.ShowResult("граф"));
        voice.Hide();
        Assert.Null(rig.View.Notice);
        rig.Typing.Watch();
        Assert.True(rig.Typing.IsActive);
        rig.Keyboard.Receive!(new(TypedEdit.NewLine));
        rig.Typing.Insert("связный?");
        Assert.Equal("Почему граф\nсвязный?", rig.Typing.Finish());
        return Task.CompletedTask;
    });

    [Fact]
    public void LayoutKeepsTheEndOfTheQuestionTheNoticeAndEmptyLines()
    {
        List<string> Wrap(string line) => AnswerLines.Wrap(line, 6, text => text.Length);
        Assert.Equal(["подск", "азка"], TypedQuestionView.Arrange("", null, "подсказка", 1, line => AnswerLines.Wrap(line, 5, t => t.Length)));
        Assert.Equal(["три", "", "▏"], TypedQuestionView.Arrange("один\nдва\nтри\n\n", null, "", 3, Wrap));
        Assert.Equal(["Пауза", "два▏"], TypedQuestionView.Arrange("один\nдва", "Пауза", "", 1, Wrap));
        Assert.Equal(["Слушаю"], TypedQuestionView.Arrange(null, "Слушаю", "подсказка", 4, line => [line]));
        Assert.Equal(["слово", "▏"], TypedQuestionView.Arrange("слово ", null, "", 4, Wrap));
    }

    private static readonly PixelRect Area = new(0, 0, 1000, 800);

    private static PixelRect Place(int x, int y, int dx, int dy, PixelRect? answer = null) =>
        CursorPlacement.FitQuestion(Area, (x, y), 1, 300, 60, dx, dy, answer);

    [Fact]
    public void TextSitsAboveThePointerAndAvoidsTheAnswer()
    {
        PixelRect Default(int y, PixelRect? answer) => Place(100, y, 28, -10, answer);
        Assert.Equal(new PixelRect(128, 330, 300, 60), Default(400, null));
        Assert.Equal(330, Default(400, new(128, 436, 300, 90)).Y);
        // Near the bottom the answer itself moves above the pointer.
        Assert.Equal(550, Default(790, new(128, 610, 300, 144)).Y);
        Assert.Equal(66, Default(30, null).Y);
        Assert.Equal(6, Default(30, new(128, 66, 300, 90)).Y);
        Assert.Equal(130, Default(4, new(128, 40, 300, 90)).Y);
        // An answer in the corner is not in the way and must not attract the question.
        Assert.Equal(66, Default(30, new(700, 760, 260, 24)).Y);
        Assert.InRange(Default(30, new(0, 0, 1000, 800)).Y, 0, 740);
        Assert.InRange(CursorPlacement.FitQuestion(Area, (990, 400), 2, 300, 60, 28, -10, null).Right, 0, 1000);
    }

    [Fact]
    public void TextMovesInAnyDirectionFromThePointer()
    {
        Assert.Equal(new PixelRect(350, 320, 300, 60), Place(500, 400, -150, -20));
        Assert.Equal(new PixelRect(100, 440, 300, 60), Place(500, 400, -400, 40));
        Assert.Equal(new PixelRect(500, 400, 300, 60), Place(500, 400, 0, 0));
        // A far text comes closer at the edge before it changes the side.
        Assert.Equal(140, Place(500, 400, 28, -200).Y);
        Assert.Equal(0, Place(500, 100, 28, -200).Y);
        Assert.Equal(96, Place(500, 60, 28, -200).Y);
        Assert.Equal(740, Place(500, 700, 28, 200).Y);
        Assert.Equal(660, Place(500, 730, 28, 200).Y);
        Assert.Equal(0, Place(40, 400, -150, -20).X);
        // Below the pointer the answer keeps its place and the question goes under it.
        Assert.Equal(526, Place(100, 400, 28, 36, new(128, 436, 300, 90)).Y);
        Assert.Equal(630, Place(100, 700, 28, 10, new(128, 736, 300, 60)).Y);
    }

    [Fact]
    public void TextNeverLeavesTheDisplayOrCoversTheAnswer()
    {
        var area = new PixelRect(-1200, 40, 1200, 700);
        foreach (var scale in new[] { 1.0, 1.5, 2.0 })
        foreach (var dx in new[] { -640, -158, 0, 28, 640 })
        foreach (var dy in new[] { -400, -10, 0, 36, 400 })
        for (var x = area.X; x < area.Right; x += 57)
        for (var y = area.Y; y < area.Bottom; y += 23)
        {
            var answer = CursorPlacement.Fit(area, (x, y), scale, 316, 88, 28, 36);
            foreach (var shown in new PixelRect?[] { null, answer })
            {
                var frame = CursorPlacement.FitQuestion(area, (x, y), scale, 300, 60, dx, dy, shown);
                Assert.Equal(frame, CaptureGeometry.Intersect(frame, area));
                if (shown is { } taken) Assert.True(CaptureGeometry.Intersect(frame, taken).IsEmpty, $"{scale} {dx} {dy} {x},{y}");
            }
        }
    }

    [Theory]
    [InlineData(TextTint.Automatic)]
    [InlineData(TextTint.Black)]
    [InlineData(TextTint.Amber)]
    public Task OutlineKeepsTheTextReadableWithoutABackdrop(TextTint tint) => UiThread.Run(() =>
    {
        var window = new AnswerLineWindow();
        try
        {
            var output = new TextOutputSettings
            {
                Destination = TextDestination.CursorCard, CursorTint = tint, CursorShadow = false, CursorFontSize = 13, CursorLines = 2
            };
            window.Present(new(-20000, -20000, 300, 60), AnswerPalette.LightOnDark, "", 1, output, outline: true);
            var scale = VisualTreeHelper.GetDpi(window).DpiScaleX;
            window.Present(new(-20000, -20000, (int)(300 * scale), (int)(44 * scale)), AnswerPalette.LightOnDark,
                "Почему окно не попадает в захват?\nПро▏", 1, output, outline: true);
            window.UpdateLayout();
            Assert.Null(window.Effect);
            foreach (var (name, brush) in new (string, Brush)[] { ("white", Brushes.White), ("black", Brushes.Black),
                         ("grey", Brushes.Gray), ("page", Page()) })
            {
                var pixels = Draw(window, brush, $"question-outline-{tint}-{name}.png", out var width, out var height);
                if (name == "page") continue;
                int Level(int x, int y) => pixels[(y * width + x) * 4 + 1];
                var back = Level(width - 1, height - 1);
                // Nothing but the letters: the free part of the second line is the page itself.
                for (var x = width / 2; x < width; x++) Assert.Equal(back, Level(x, height * 3 / 4));
                var contrast = Enumerable.Range(0, width * height).Count(i => Math.Abs(pixels[i * 4 + 1] - back) > 110);
                Assert.True(contrast > 300 * scale * scale, $"{tint} on {name}: {contrast}");
            }
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    /// <summary>Alternating dark and light lines, like a page of text.</summary>
    private static Brush Page() => new LinearGradientBrush(new GradientStopCollection
    {
        new(Colors.White, 0), new(Colors.White, 0.5), new(Colors.DimGray, 0.5), new(Colors.DimGray, 1)
    }, new System.Windows.Point(0, 0), new System.Windows.Point(9, 9))
    { MappingMode = BrushMappingMode.Absolute, SpreadMethod = GradientSpreadMethod.Repeat };

    [Fact]
    public Task FieldUsesItsOwnLayoutAndFollowsChangedSettings() => UiThread.Run(() =>
    {
        var privacy = WindowPrivacy.Current;
        var wasEnabled = privacy.Enabled;
        var settings = new MemorySettingsStore();
        var profile = settings.Current.ActiveProfile;
        profile.AnswerOutput.CursorOpacity = 1;
        profile.Question.ShowText = true;
        using var view = new TypedQuestionView(settings, () => null);
        try
        {
            privacy.SetProtection(true);
            var question = string.Join(" ", Enumerable.Repeat("вопрос", 40));
            Assert.Null(view.Show(question, null));
            var window = view.Window!;
            string Text() => System.Windows.Automation.AutomationProperties.GetName(window);
            Assert.Equal(4, Text().Split('\n').Length);
            var before = (window.ActualWidth, window.ActualHeight);

            // The answer has its own size.
            (profile.AnswerOutput.CursorLines, profile.AnswerOutput.CursorWidth, profile.AnswerOutput.CursorFontSize) = (8, 640, 28);
            Assert.True(view.Follow());
            window.UpdateLayout();
            Assert.Equal(before, (window.ActualWidth, window.ActualHeight));

            (profile.Question.Lines, profile.Question.Width, profile.Question.FontSize) = (2, 500, 20);
            Assert.True(view.Follow());
            window.UpdateLayout();
            Assert.Equal(2, Text().Split('\n').Length);
            Assert.InRange(window.ActualWidth, before.ActualWidth + 50, 501);

            // The state of a spoken question appears in the same field.
            Assert.Null(view.Show(null, "Слушаю"));
            Assert.Equal("Слушаю", Text());
            view.Hide();
            Assert.False(view.Follow());
        }
        finally { privacy.SetProtection(wasEnabled); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RealViewDrawsProtectedTextAndForgetsIt(bool stealth) => UiThread.Run(() =>
    {
        var privacy = WindowPrivacy.Current;
        var wasEnabled = privacy.Enabled;
        var settings = new MemorySettingsStore();
        settings.Current.StealthMode = stealth;
        settings.Current.ActiveProfile.Question.ShowText = true;
        using var view = new TypedQuestionView(settings, () => null);
        try
        {
            privacy.SetProtection(false);
            if (stealth) Assert.Equal(TypedQuestionView.Unprotected, view.Show("", null));
            privacy.SetProtection(true);
            foreach (var (name, text, notice) in new[] { ("hint", "", (string?)null),
                         ("text", "Почему окно не попадает в захват?\nОтветь коротко", null),
                         ("pause", "Почему окно не попадает", QuestionTyping.HigherRightsNotice) })
            {
                Assert.Null(view.Show(text, notice));
                Assert.True(view.Follow());
                Save(view.Window!, $"typed-question-{name}.png");
            }
            view.Hide();
            Assert.False(view.Follow());
            Assert.Equal("", System.Windows.Automation.AutomationProperties.GetName(view.Window!));
            privacy.Hide();
            Assert.NotNull(view.Show("текст", null));
            Assert.False(view.Window!.IsVisible);
        }
        finally
        {
            privacy.Resume();
            privacy.SetProtection(wasEnabled);
        }
        return Task.CompletedTask;
    });

    [Fact]
    public Task HiddenQuestionLeavesOnlyTheMarkUntilTheTextIsSwitchedOn() => UiThread.Run(() =>
    {
        var privacy = WindowPrivacy.Current;
        var wasEnabled = privacy.Enabled;
        var settings = new MemorySettingsStore();
        var profile = settings.Current.ActiveProfile;
        using var view = new TypedQuestionView(settings, () => null, () => "Память диалога: 3");
        try
        {
            privacy.SetProtection(true);
            string Text() => System.Windows.Automation.AutomationProperties.GetName(view.Window!);
            // The words and their number stay out of the window, so neither the screen nor a screen reader gives them away.
            foreach (var text in new[] { "", "секрет", "секрет\nна трёх\nстроках" })
            {
                Assert.Null(view.Show(text, null));
                Assert.True(view.Window!.IsVisible);
                Assert.Equal(TypedQuestionView.Mark, Text());
            }
            Save(view.Window!, "typed-question-mark.png");
            // Who gets the keys and whether the microphone is on must stay readable.
            Assert.Null(view.Show("секрет", QuestionTyping.HigherRightsNotice));
            Assert.StartsWith("Пауза", Text());
            Assert.EndsWith("\n" + TypedQuestionView.Mark, Text());
            Assert.DoesNotContain("секрет", Text());
            Assert.Null(view.Show(null, "Слушаю"));
            Assert.Equal("Слушаю", Text());

            Assert.Null(view.Show("секрет", null));
            var size = view.Window!.ActualHeight;
            profile.Question.FontSize = 28;
            Assert.True(view.Follow());
            view.Window.UpdateLayout();
            Assert.True(view.Window.ActualHeight > size);
            Assert.Equal(TypedQuestionView.Mark, Text());
            profile.Question.ShowText = true;
            Assert.True(view.Follow());
            Assert.StartsWith("секрет", Text());
            profile.Question.ShowText = false;
            Assert.True(view.Follow());
            Assert.Equal(TypedQuestionView.Mark, Text());
        }
        finally { privacy.SetProtection(wasEnabled); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task RecognizedQuestionIsShownOnlyWithTheText(bool shown) => UiThread.Run(() =>
    {
        var view = new FakeView { ShowsText = shown };
        var status = new VoiceStatus(new Rig().Typing, view);
        Assert.True(status.Show("Слушаю"));
        Assert.Equal("Слушаю", view.Notice);
        status.Hide();
        Assert.Equal(shown, status.ShowResult("секрет"));
        Assert.Equal(shown, view.Visible);
        Assert.Equal(shown ? "секрет" : "Слушаю", view.Notice);
        return Task.CompletedTask;
    });

    private static void Save(AnswerLineWindow window, string name) => Draw(window, Brushes.White, name, out _, out _);

    private static byte[] Draw(AnswerLineWindow window, Brush page, string name, out int width, out int height)
    {
        window.UpdateLayout();
        var scale = VisualTreeHelper.GetDpi(window).DpiScaleX;
        (width, height) = ((int)(window.ActualWidth * scale), (int)(window.ActualHeight * scale));
        var bitmap = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var backdrop = new DrawingVisual();
        using (var context = backdrop.RenderOpen())
            context.DrawRectangle(page, null, new System.Windows.Rect(0, 0, window.ActualWidth, window.ActualHeight));
        bitmap.Render(backdrop);
        bitmap.Render(window);
        var folder = Path.Combine(Path.GetTempPath(), "capt-window-renders");
        Directory.CreateDirectory(folder);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name));
        encoder.Save(file);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        return pixels;
    }
}
