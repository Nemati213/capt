using System.IO;
using System.Windows;
using System.Windows.Controls;
using Capt.App.Audio;
using Capt.App.UI;
using Capt.Core;
using static Capt.App.Tests.WindowlessPage;
using Forms = System.Windows.Forms;

namespace Capt.App.Tests;

/// <summary>Dialogs, pickers, reading windows, notifications and the tray menu, drawn without showing any of them.</summary>
public sealed class SmallWindowLayoutTests
{
    // A Windows 11 frame takes about 16 × 39 device-independent pixels from the window size.
    private const double Frame = 16, Caption = 39;

    [Fact]
    public Task FallbackDialogKeepsCancelAsDefaultAcrossThemeChanges() => UiThread.Run(async () =>
    {
        using var themes = Themes("light", out var settings);
        var dialog = PrivateDialog.CreateFallbackDialog(null,
            new FallbackOffer(ApiProvider.OpenRouter, "main", "backup", 1, 0, false));
        var page = Detach(dialog, background: "CardBrush");
        try
        {
            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark, AppTheme.Light })
            {
                settings.Current.Theme = theme;
                themes.Refresh();
                ApplyPalette(page);
                var size = await LayoutToHeight(page, dialog.Width - Frame);
                var cancel = Assert.Single(Descendants<Button>(page).Where(button => button.IsDefault));
                Assert.True(cancel.IsCancel);
                Assert.Same(Application.Current.FindResource("CardBrush"), page.Background);
                var footer = Assert.IsType<Border>(((StackPanel)page.Child).Children[1]);
                Assert.Same(Application.Current.FindResource("PanelBrush"), footer.Background);
                Save(page, size, $"small-fallback-{theme}.png");
            }
        }
        finally { dialog.Close(); }
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    [InlineData("contrast")]
    public Task DialogsAndPickersKeepTheirActionsVisible(string palette) => UiThread.Run(async () =>
    {
        using var themes = Themes(palette, out var settings);
        CaptWindow.IsQuitting = true;

        var plain = PrivateDialog.Create(null, "Capt", "Удалить профиль «Лекции»? Записи сохранятся.", "Удалить");
        await Check(plain, "confirm-short");
        var detailed = PrivateDialog.Create(null, "Удаление записи",
            "Переместить запись от 22 декабря 2026 в корзину?\n\n2026-12-22_12-20-10.wav\n2026-12-22_12-20-10.txt", "В корзину");
        var text = TextOf(Assert.IsType<TextBlock>(Assert.IsType<ScrollViewer>(((StackPanel)detailed.Content).Children[0]).Content));
        Assert.Contains("в корзину?", text);
        Assert.Contains("2026-12-22_12-20-10.txt", text);
        await Check(detailed, "confirm-details");

        var prompt = new PromptEditorWindow(new SystemPrompt { Name = "Кратко", Text = "Отвечай кратко." });
        await Check(prompt, "prompt-editor");

        var picker = new QuickPickWindow();
        string? blocked = null;
        QuickPickContent Build() => new("Профиль", "Профиль задаёт источник и вывод текста.",
        [
            new("Основной", "chrome · Краткое резюме", true, () => { }),
            new("Лекции", null, false, () => { }),
            new("Созвоны с очень длинным названием профиля, которое не помещается в строку", "Teams · Итоги созвона", false, () => { })
        ], blocked);
        picker.Load(CaptAction.PickProfile, Build, () => true);
        await Check(picker, "quick-pick");
        var second = new QuickPickWindow();
        blocked = "Идёт запись. Остановите её, чтобы сменить выбор.";
        second.Load(CaptAction.PickProfile, Build);
        await Check(second, "quick-pick-blocked");

        foreach (var sources in new AudioSource[][] { [], [FakeRecording.Source, FakeRecording.Source with { Pid = 4321 }] })
        {
            var recording = new RecordingSession(new FakeRecording().Start, settings: new MemorySettingsStore(), listSources: () => sources);
            recording.RefreshSources();
            var chooser = new RecordingSourceWindow(recording);
            chooser.Refresh(); // Normally runs when the window appears.
            Assert.Equal(sources.Length == 0, chooser.Empty.Visibility == Visibility.Visible);
            chooser.Sources.SelectedIndex = sources.Length - 1;
            Assert.Equal(sources.Length > 0, chooser.StartButton.IsEnabled);
            await Check(chooser, sources.Length == 0 ? "source-empty" : "source-list", new Size(chooser.MinWidth, chooser.MinHeight));
        }

        async Task Check(Window window, string name, Size? minimum = null)
        {
            var page = Detach(window, background: window is QuickPickWindow ? "PanelBrush" : "CardBrush");
            try
            {
                var size = minimum is { } m ? new Size(m.Width - Frame, m.Height - Caption)
                    : await LayoutToHeight(page, window.Width - Frame);
                await Layout(page, size);
                Save(page, size, $"small-{name}-{palette}.png");
                foreach (var button in Descendants<Button>(page).Where(b => b.ActualWidth > 0))
                {
                    var bounds = Bounds(button, page);
                    Assert.True(bounds.Left >= 10 && bounds.Right <= size.Width - 10 && bounds.Bottom <= size.Height - 6, $"{name}: {button.Content} is cut off");
                }
            }
            finally { window.Close(); }
        }
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    [InlineData("contrast")]
    public Task ReadingWindowsAndGuideFit(string palette) => UiThread.Run(async () =>
    {
        using var themes = Themes(palette, out var settings);
        CaptWindow.IsQuitting = true;
        var (session, _, client) = WindowRenderTests.CreateSession();
        using var ticker = new TickerPresenter(session);
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        client.Response = Task.FromResult(string.Join("\n", Enumerable.Range(1, 30).Select(i =>
            $"{i}. List.of() создаёт неизменяемый список, поэтому add() выбрасывает исключение.")));
        await session.SendAsync();

        var answer = new AnswerWindow(session, settings, ticker, new WindowRenderTests.NoCommands());
        var view = (AnswerView)answer.Content;
        var answerPage = Detach(answer, session, "CardBrush");
        foreach (var (width, height) in new[] { (answer.Width, answer.Height), (answer.MinWidth, answer.MinHeight) })
        {
            var size = new Size(width - Frame, height - Caption);
            await Layout(answerPage, size);
            Save(answerPage, size, $"small-answer-{width}-{palette}.png");
            Assert.True(view.Body.ActualHeight >= 30, $"{view.Body.ActualHeight} left for the answer at {size}");
            Assert.True(Bounds(view.TickerButton, answerPage).Bottom <= size.Height);
            Assert.True(Bounds(view.FollowUpButton, answerPage).Right <= size.Width);
        }

        var reader = new LineReaderWindow(view.Body, 0);
        var readerPage = Detach(reader, background: "CardBrush");
        var readerSize = await LayoutToHeight(readerPage, reader.Width - Frame);
        Save(readerPage, readerSize, $"small-reader-{palette}.png");
        Assert.False(reader.PrevLine.IsEnabled);
        Assert.True(reader.NextLine.IsEnabled);
        Assert.StartsWith("1 / ", reader.LineNumber.Text);
        reader.Close();

        var strip = new TickerWindow(session, session.Answer!);
        var stripPage = Detach(strip, background: "CardBrush");
        var stripSize = new Size(strip.Width - Frame, strip.Height - Caption);
        await Layout(stripPage, stripSize);
        Save(stripPage, stripSize, $"small-ticker-{palette}.png");
        Assert.True(Bounds(strip.Track, stripPage).Bottom <= Bounds(strip.PauseButton, stripPage).Top);
        Assert.True(strip.TickerText.ActualHeight <= strip.Track.ActualHeight + 0.5);
        strip.Close();

        var fake = new FakeRecording();
        var recording = new RecordingSession(fake.Start, listSources: () => [FakeRecording.Source]);
        var live = new LiveTranscriptWindow(recording, settings);
        live.SetContent(new DisplayAnswer("ИИ по снимку", session.Answer!, null), new TextOutputSettings());
        var livePage = Detach(live);
        var liveSize = new Size(live.Width - Frame, live.Height - Caption);
        await Layout(livePage, liveSize);
        Save(livePage, liveSize, $"small-live-{palette}.png");
        live.Close();

        var guide = new ShortcutGuideWindow(settings);
        var guidePage = Detach(guide);
        foreach (var stealth in new[] { false, true })
        {
            (stealth ? guide.StealthTab : guide.NormalTab).IsChecked = true;
            var size = new Size(guide.Width - Frame, guide.Height - Caption);
            await Layout(guidePage, size);
            Save(guidePage, size, $"small-guide-{(stealth ? "stealth" : "normal")}-{palette}.png");
            Assert.All(Descendants<ScrollViewer>(guidePage), scroll => Assert.Equal(0, scroll.ScrollableWidth));
        }
        guide.Close();
        answer.Close();
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    [InlineData("contrast")]
    public Task NotificationsAndTrayMenuFollowTheTheme(string palette) => UiThread.Run(async () =>
    {
        using var themes = Themes(palette, out _);
        foreach (var error in new[] { false, true })
        {
            var toast = new FeedbackToast();
            toast.SetMessage(error ? "Буфер обмена занят другой программой. Повторите позже." : "Текст добавлен · Снимки 2/5 · Тексты 1", error);
            var page = Detach(toast, background: "SubtleBrush");
            page.Child.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            page.Child.SetValue(FrameworkElement.MarginProperty, new Thickness(12));
            var size = await LayoutToHeight(page, 420);
            Save(page, size, $"small-toast-{(error ? "error" : "done")}-{palette}.png");
            Assert.Equal(error ? "Буфер обмена занят другой программой. Повторите позже." : "Текст добавлен · Снимки 2/5 · Тексты 1", toast.Text);
            toast.Close();
        }

        using var menu = new Forms.ContextMenuStrip { Renderer = new TrayMenuRenderer() };
        var selected = new Forms.ToolStripMenuItem("Отправить буфер и новые фразы в ИИ") { ShortcutKeyDisplayString = "Ctrl+Alt+G" };
        var output = new Forms.ToolStripMenuItem("Вывод текста");
        output.DropDownItems.Add("Расшифровка");
        menu.Items.AddRange(
        [
            new Forms.ToolStripMenuItem("Защита окон включена") { Enabled = false },
            new Forms.ToolStripMenuItem("Снять область") { ShortcutKeyDisplayString = "Ctrl+Alt+R" },
            selected, output, new Forms.ToolStripSeparator(),
            new Forms.ToolStripMenuItem("Stealth Mode") { Checked = true, ShortcutKeyDisplayString = "Ctrl+Alt+Shift+S" },
            new Forms.ToolStripMenuItem("Завершить Capt")
        ]);
        // Creating the handle lets the menu lay itself out and paint into a bitmap. It is never opened.
        TrayMenuRenderer.Prepare(menu);
        menu.Size = menu.GetPreferredSize(System.Drawing.Size.Empty);
        menu.PerformLayout();
        selected.Select();
        using var bitmap = new System.Drawing.Bitmap(menu.Width, menu.Height);
        menu.DrawToBitmap(bitmap, new System.Drawing.Rectangle(System.Drawing.Point.Empty, menu.Size));
        Assert.False(menu.Visible);
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "capt-window-renders")).FullName;
        bitmap.Save(Path.Combine(folder, $"small-tray-{palette}.png"));
        var card = ((System.Windows.Media.SolidColorBrush)Application.Current.FindResource("CardBrush")).Color;
        Assert.Equal(System.Drawing.Color.FromArgb(card.R, card.G, card.B).ToArgb(), bitmap.GetPixel(bitmap.Width - 6, 12).ToArgb());
    });

    private static ThemeManager Themes(string palette, out MemorySettingsStore settings)
    {
        WindowRenderTests.EnsureAppResources();
        settings = new MemorySettingsStore();
        return new ThemeManager(settings.Current, () => palette == "dark", () => palette == "contrast");
    }
}
