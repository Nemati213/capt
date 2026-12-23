using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Capt.App.Audio;
using Capt.App.UI;
using Capt.Core;
using static Capt.App.Tests.WindowlessPage;

namespace Capt.App.Tests;

public sealed class WorkspaceLayoutTests
{
    // Client areas of the default 1040 × 680 window and of the smallest 820 × 560 one.
    private static readonly Size Normal = new(1024, 641), Smallest = new(804, 521);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task SnapshotStatesFitBothSizes(bool dark, bool stealth) => UiThread.Run(async () =>
    {
        WindowRenderTests.EnsureAppResources();
        var (session, settings, client) = WindowRenderTests.CreateSession(stealth);
        using var themes = new ThemeManager(settings.Current, () => dark, () => false);
        using var ticker = new TickerPresenter(session);
        var window = new WorkspaceWindow(session, new WindowRenderTests.NoCommands(), settings, ticker, new RecordingSession(settings: settings));
        var page = Detach(window, session);
        var suffix = (dark ? "dark" : "light") + (stealth ? "-stealth" : "");
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await Check("empty");
            Assert.Equal(Visibility.Visible, window.EmptyPanel.Visibility);
            Assert.Equal(Visibility.Collapsed, window.Browse.Visibility);
            Assert.Equal(Visibility.Collapsed, window.PromptPicker.Visibility);
            Assert.Same(window.FindResource("DisabledTextBrush"), window.SendButton.Foreground);
            Assert.Contains("Ctrl+Alt+R", window.EmptyHint.Text);

            await session.LoadApiKeyIfNeededAsync();
            for (var i = 0; i < 3; i++) await session.CaptureAsync(false);
            var shots = session.Buffer.Screenshots.ToArray();
            session.Prompt = "Почему программа падает на восьмой строке? Как это исправить?";
            session.SaveSystemPrompt(new SystemPrompt { Name = "Кратко", Text = "Отвечай кратко." });
            await Check("ready");
            Assert.Equal("Снимок 3 из 3", window.Position.Text);
            Click(window.NextShot);
            Assert.Same(shots[0], session.Screenshot);
            Click(window.PreviousShot);
            Assert.Same(shots[2], session.Screenshot);
            Assert.Equal(["Без системного промпта", "Кратко"], window.PromptPicker.Items.Cast<SystemPrompt>().Select(p => p.Name));
            Assert.Equal(session.ActiveSystemPrompt?.Id, ((SystemPrompt)window.PromptPicker.SelectedItem).Id);
            window.PromptPicker.SelectedIndex = 0;
            Assert.Null(session.ActiveSystemPrompt);
            Assert.Equal(0, window.PromptPicker.SelectedIndex);
            window.PromptPicker.SelectedIndex = 1;
            Assert.Equal("Кратко", session.ActiveSystemPrompt?.Name);

            client.Response = pending.Task;
            var sending = session.SendAsync();
            await Check("sending");
            Assert.Equal(Visibility.Collapsed, window.Result.ReadyMark.Visibility);
            Assert.Equal(Visibility.Visible, window.Result.CancelAnalysisButton.Visibility);
            pending.SetResult(string.Join("\n", Enumerable.Range(1, 60).Select(i =>
                $"{i}. List.of() создаёт неизменяемый список, поэтому add() выбрасывает исключение.")));
            await sending;
            await Check("answer");
            Assert.Equal(Visibility.Visible, window.Result.ReadyMark.Visibility);
            Assert.Equal(Visibility.Visible, window.Result.CopyButton.Visibility);
            Assert.Equal(Visibility.Visible, window.Result.OpenButton.Visibility);
            Assert.True(window.Result.Body.ExtentHeight > window.Result.Body.ViewportHeight);
            Assert.Equal("Снимок 2 из 2", window.Position.Text);
            Assert.Equal(Bounds(window.Result.FollowUpButton, page).Top, Bounds(window.Result.TickerButton, page).Top);

            // Exercise WPF rounding at monitor DPIs without changing the desktop's display settings.
            await foreach (var percent in LayoutAtCommonScales(page, Smallest))
            {
                Assert.Equal(percent / 100d, VisualTreeHelper.GetDpi(window.PromptBox).DpiScaleX);
                Assert.True(Bounds(window.HistoryTab, page).Right < Bounds(window.GuideButton, page).Left);
                Assert.True(Bounds(window.SettingsButton, page).Right <= Smallest.Width);
                Assert.True(Bounds(window.SendButton, page).Bottom <= Smallest.Height);
                Assert.True(window.Result.Body.ActualHeight >= 45);
                Save(page, Smallest, $"snapshots-answer-{percent}-{suffix}.png");
            }

            client.Fail = true;
            session.FallbackModel = "other/model";
            await session.SendAsync();
            await Check("error");
            Assert.Equal("Ошибка", window.Result.Status.Text);
            Assert.Equal(Visibility.Collapsed, window.Result.ReadyMark.Visibility);
            Assert.Equal(Visibility.Visible, window.Result.FallbackButton.Visibility);
        }
        finally
        {
            pending.TrySetCanceled();
            CaptWindow.IsQuitting = true;
            window.Close();
        }

        async Task Check(string state)
        {
            foreach (var size in new[] { Normal, Smallest })
            {
                await Layout(page, size);
                Save(page, size, $"snapshots-{state}-{(size == Normal ? "normal" : "small")}-{suffix}.png");
                Assert.True(Bounds(window.HistoryTab, page).Right < Bounds(window.GuideButton, page).Left, "Tabs overlap the actions");
                Assert.True(window.Result.Body.ActualHeight >= 45, $"Answer height {window.Result.Body.ActualHeight} in {state} at {size}");
                Assert.True(Bounds(window.BufferStatus, page).Bottom <= size.Height);
                foreach (var part in new FrameworkElement[] { window.SettingsButton, window.SendButton, window.PromptPicker, window.PromptHint,
                             window.Result.FollowUpButton, window.Result.TickerButton, window.Result.FallbackButton, window.Result.OpenButton })
                {
                    if (part.ActualWidth == 0) continue;
                    var bounds = Bounds(part, page);
                    Assert.True(bounds.Right <= size.Width - 15 && bounds.Bottom <= size.Height, $"{part.Name} is cut off in {state} at {size}");
                }
            }
        }
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    [InlineData("contrast")]
    public Task OtherSectionsFitBothSizes(string palette) => UiThread.Run(async () =>
    {
        WindowRenderTests.EnsureAppResources();
        var (session, settings, client) = WindowRenderTests.CreateSession();
        using var themes = new ThemeManager(settings.Current, () => palette == "dark", () => palette == "contrast");
        using var ticker = new TickerPresenter(session);
        var music = Directory.CreateTempSubdirectory("capt-layout-");
        var fake = new FakeRecording();
        var recording = new RecordingSession(fake.Start, Path.Combine(music.FullName, "live"), settings: settings, listSources: () => [FakeRecording.Source]);
        var window = new WorkspaceWindow(session, new WindowRenderTests.NoCommands(), settings, ticker, recording);
        window.History.MusicFolder = music.FullName; // Never the user's own recordings.
        var page = Detach(window, session);
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await session.LoadApiKeyIfNeededAsync();
            window.TranscriptionTab.IsSelected = true;
            await Check("transcript-empty", window.Transcription, window.Transcription.Transcript);
            Assert.Equal(Visibility.Visible, window.Transcription.Empty.Visibility);
            Assert.Contains("Ctrl+Alt+B", window.Transcription.EmptyHint.Text);

            recording.Configure(FakeRecording.Source, "ru");
            await recording.ToggleAsync();
            await Check("transcript-listening", window.Transcription, window.Transcription.Transcript);
            Assert.Equal(Visibility.Visible, window.Transcription.RecordingMark.Visibility);
            Assert.Equal("Жду первую фразу", window.Transcription.EmptyTitle.Text);
            for (var i = 0; i < 40; i++)
                fake.Publish!(FakeRecording.Phrase with { Start = i * 5, End = i * 5 + 4, Text = $"Фраза {i + 1}. Введение в теорию графов и поиск кратчайшего пути." });
            await Check("transcript-text", window.Transcription, window.Transcription.Transcript);
            Assert.Equal(Visibility.Collapsed, window.Transcription.Empty.Visibility);
            Assert.True(window.Transcription.Transcript.VerticalOffset > 0);

            var buffer = window.Attachments;
            window.BufferTab.IsSelected = true;
            Load(buffer);
            await Check("buffer-empty", buffer, buffer.Empty);
            Assert.Equal(Visibility.Visible, buffer.RecordingBar.Visibility);
            await session.CaptureAsync(false);
            await session.CaptureAsync(false);
            session.AttachClipboardText(string.Join("\n", Enumerable.Repeat("  display: grid;  /* пример вложения с отступами */", 40)));
            await Check("buffer-image", buffer, buffer.Preview);
            buffer.Items.SelectedIndex = 2;
            await Check("buffer-text", buffer, buffer.TextPreview);
            Assert.Equal(3, buffer.Items.Items.Count);
            client.Response = pending.Task;
            var sending = session.SendAsync();
            await Check("buffer-sending", buffer, buffer.TextPreview);
            pending.SetResult("Ответ");
            await sending;
            await recording.ToggleAsync();

            var history = window.History;
            window.HistoryTab.IsSelected = true;
            Load(history);
            await history.Loading;
            await Check("history-empty", history, history.Entries);
            Assert.Equal(Visibility.Visible, history.Empty.Visibility);
            var capt = music.CreateSubdirectory("Capt");
            for (var day = 10; day < 22; day++)
                File.WriteAllText(Path.Combine(capt.FullName, $"2026-12-{day}_12-20-10_123_5555.txt"),
                    string.Join("\n", Enumerable.Range(1, 60).Select(i => $"[00:{i:00}] Начнём с поиска в ширину, шаг {i}.")));
            history.Refresh();
            await history.Loading;
            await Check("history-text", history, history.Preview);
            Assert.Equal(12, history.Entries.Items.Count);
            Assert.True(history.Analyze.IsEnabled);
        }
        finally
        {
            pending.TrySetCanceled();
            await recording.FinishAsync();
            CaptWindow.IsQuitting = true;
            window.Close();
            music.Delete(recursive: true);
        }

        async Task Check(string state, UserControl section, FrameworkElement main)
        {
            foreach (var size in new[] { Normal, Smallest })
            {
                await Layout(page, size);
                var name = $"{state}-{(size == Normal ? "normal" : "small")}-{palette}";
                Save(page, size, $"section-{name}.png");
                Assert.True(main.ActualHeight >= 90, $"{name}: {main.ActualHeight} left for the content");
                foreach (var button in Descendants<Button>(page).Where(b => b.ActualWidth > 0))
                {
                    var bounds = Bounds(button, page);
                    Assert.True(bounds.Left >= 0 && bounds.Right <= size.Width - 15 && bounds.Bottom <= size.Height, $"{name}: {button.Content} is cut off");
                }
                Assert.True(Bounds(section, page).Bottom <= size.Height, name);
            }
        }
    });

    // Without a native window WPF never raises Loaded itself.
    private static void Load(UserControl section) => section.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

    [Fact]
    public Task ThemeChangeKeepsQuestionSectionAndScreenshot() => UiThread.Run(async () =>
    {
        WindowRenderTests.EnsureAppResources();
        var (session, settings, _) = WindowRenderTests.CreateSession();
        bool dark = false, contrast = false;
        using var themes = new ThemeManager(settings.Current, () => dark, () => contrast);
        using var ticker = new TickerPresenter(session);
        var window = new WorkspaceWindow(session, new WindowRenderTests.NoCommands(), settings, ticker, new RecordingSession(settings: settings));
        var page = Detach(window, session);
        try
        {
            await session.CaptureAsync(false);
            await Layout(page, Normal);
            window.PromptBox.Text = "Сохрани этот вопрос";
            var preview = window.PreviewImage.Source;
            var light = page.Background;
            window.BufferTab.IsSelected = true;
            dark = true;
            Refresh();
            await Layout(page, Normal);
            Save(page, Normal, "sections-buffer-dark.png");
            Assert.True(window.BufferTab.IsSelected);
            Assert.NotEqual(light.ToString(), page.Background.ToString());
            window.SnapshotsTab.IsSelected = true;
            contrast = true;
            Refresh();
            await Layout(page, Normal);
            Save(page, Normal, "snapshots-contrast.png");
            Assert.Equal("Сохрани этот вопрос", session.Prompt);
            Assert.Equal("Сохрани этот вопрос", window.PromptBox.Text);
            Assert.Same(preview, window.PreviewImage.Source);
        }
        finally
        {
            CaptWindow.IsQuitting = true;
            window.Close();
        }

        void Refresh()
        {
            themes.Refresh();
            ApplyPalette(page);
        }
    });
}
