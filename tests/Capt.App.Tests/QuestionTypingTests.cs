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
        Assert.Equal(["подск", "азка"], TypedQuestionView.Layout("", null, "подсказка", 1, line => AnswerLines.Wrap(line, 5, t => t.Length)));
        Assert.Equal(["три", "", "▏"], TypedQuestionView.Layout("один\nдва\nтри\n\n", null, "", 3, Wrap));
        Assert.Equal(["Пауза", "два▏"], TypedQuestionView.Layout("один\nдва", "Пауза", "", 1, Wrap));
        Assert.Equal(["Слушаю"], TypedQuestionView.Layout(null, "Слушаю", "подсказка", 4, line => [line]));
        Assert.Equal(["слово", "▏"], TypedQuestionView.Layout("слово ", null, "", 4, Wrap));
    }

    [Fact]
    public void TextSitsAboveThePointerAndAvoidsTheAnswer()
    {
        var area = new PixelRect(0, 0, 1000, 800);
        PixelRect Place(int y, PixelRect? answer) => CursorPlacement.FitAbove(area, (100, y), 1, 300, 60, 28, 10, 36, answer);
        Assert.Equal(new PixelRect(128, 330, 300, 60), Place(400, null));
        Assert.Equal(330, Place(400, new(128, 436, 300, 90)).Y);
        // Near the bottom the answer itself moves above the pointer.
        Assert.Equal(550, Place(790, new(128, 610, 300, 144)).Y);
        Assert.Equal(66, Place(30, null).Y);
        Assert.Equal(6, Place(30, new(128, 66, 300, 90)).Y);
        Assert.Equal(130, Place(4, new(128, 40, 300, 90)).Y);
        Assert.InRange(Place(30, new(0, 0, 1000, 800)).Y, 0, 740);
        Assert.InRange(CursorPlacement.FitAbove(area, (990, 400), 2, 300, 60, 28, 10, 36, null).Right, 0, 1000);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RealViewDrawsProtectedTextAndForgetsIt(bool stealth) => UiThread.Run(() =>
    {
        var privacy = WindowPrivacy.Current;
        var wasEnabled = privacy.Enabled;
        var settings = new MemorySettingsStore();
        settings.Current.StealthMode = stealth;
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

    private static void Save(AnswerLineWindow window, string name)
    {
        window.UpdateLayout();
        var scale = VisualTreeHelper.GetDpi(window).DpiScaleX;
        var bitmap = new RenderTargetBitmap((int)(window.ActualWidth * scale), (int)(window.ActualHeight * scale),
                                            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var backdrop = new DrawingVisual();
        using (var context = backdrop.RenderOpen())
            context.DrawRectangle(Brushes.White, null, new System.Windows.Rect(0, 0, window.ActualWidth, window.ActualHeight));
        bitmap.Render(backdrop);
        bitmap.Render(window);
        var folder = Path.Combine(Path.GetTempPath(), "capt-window-renders");
        Directory.CreateDirectory(folder);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name));
        encoder.Save(file);
    }
}
