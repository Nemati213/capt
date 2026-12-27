using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Capt.App.Audio;
using Capt.App.Platform;
using Capt.App.UI;
using Capt.Core;

namespace Capt.App.Tests;

/// <summary>
/// Builds the real windows with an in-memory session and renders them to PNG files for review.
/// Nothing is shown on screen and nothing is sent anywhere.
/// </summary>
public class WindowRenderTests
{
    [Fact]
    public Task LiveTranscriptReopensWithMissedPhrasesAndUsesTheFinalVersion() => UiThread.Run(async () =>
    {
        EnsureAppResources();
        var fake = new FakeRecording();
        var recording = new RecordingSession(fake.Start, listSources: () => [FakeRecording.Source]);
        var window = new LiveTranscriptWindow(recording, new MemorySettingsStore());
        try
        {
            recording.Configure(FakeRecording.Source, "ru");
            await recording.ToggleAsync();
            Render(window, "live-waiting.png");
            fake.Publish!(FakeRecording.Phrase);
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            Assert.Contains(FakeRecording.Phrase.Text, window.Transcript.Text);
            window.Hide();
            fake.Publish(FakeRecording.Phrase with { Start = 2, End = 4, Text = "Следующая фраза" });
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            Assert.Empty(window.Transcript.Text);
            Render(window, "live-transcript.png");
            Assert.Equal(recording.CurrentTranscript, window.Transcript.Text);
            Assert.Contains("Следующая фраза", window.Transcript.Text);
            Assert.Equal(0, fake.Stops);
            window.SetContent(new DisplayAnswer("ИИ по снимку", "**Тестовый** ответ: $\\frac{x^2}{2}$", null),
                new TextOutputSettings { FontSize = 17, Tint = TextTint.Amber, TextOpacity = 7 });
            Render(window, "live-answer.png");
            Assert.Equal(17, window.Transcript.FontSize);
            Assert.Equal(0.7, window.Transcript.Foreground.Opacity);
            fake.Publish(FakeRecording.Phrase with { Text = "Пока читали ответ" });
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            Assert.Equal("Тестовый ответ: x²/2", window.Transcript.Text);
            window.SetContent(null, new TextOutputSettings());
            Render(window, "live-return.png");
            Assert.Equal(recording.CurrentTranscript, window.Transcript.Text);
            Assert.Contains("Пока читали ответ", window.Transcript.Text);
            Assert.Equal(14, window.Transcript.FontSize);
            Assert.Equal(1, window.Transcript.Foreground.Opacity);
            fake.Lines = [FakeRecording.Phrase with { Text = "После уточнения" }];
            await recording.ToggleAsync();
            Assert.Equal(fake.Lines[0].ToString(), window.Transcript.Text);
        }
        finally
        {
            await recording.FinishAsync();
            window.Close();
        }
    });

    [Fact]
    public Task RecordingChooserRequiresConfirmationAndCanBeCancelledInStealth() => UiThread.Run(async () =>
    {
        EnsureAppResources();
        var (session, settings, _) = CreateSession(stealth: true);
        var fake = new FakeRecording();
        var first = FakeRecording.Source;
        var second = first with { Pid = 4321 };
        var other = first with { ProcessName = "Music", Pid = 123 };
        var available = new[] { other, first, second };
        settings.Current.ActiveProfile.ProcessName = first.ProcessName;
        var recording = new RecordingSession(fake.Start, settings: settings, listSources: () => available);
        var chooser = new RecordingSourceWindow(recording);
        recording.SourceRequired += () => Render(chooser, "recording-source.png");
        try
        {
            await recording.ToggleAsync();
            Assert.True(chooser.IsVisible);
            Assert.Contains("несколько", chooser.Hint.Text);
            Assert.False(chooser.StartButton.IsEnabled);
            Assert.Equal([first, second, other], chooser.Sources.Items.Cast<AudioSource>());
            chooser.Sources.SelectedItem = second;
            chooser.CancelButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert.False(chooser.IsVisible);
            Assert.Empty(fake.Started);
            Assert.Null(recording.Source);
            available = [other];
            await recording.ToggleAsync();
            Assert.Contains("недоступен", chooser.Hint.Text);
            Assert.False(chooser.StartButton.IsEnabled);
            chooser.Sources.SelectedItem = other;
            Assert.True(chooser.StartButton.IsEnabled);
            chooser.StartButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert.False(chooser.IsVisible);
            Assert.Same(other, Assert.Single(fake.Started));
            Assert.Equal("Music", recording.PreferredProcessName);
            Assert.True(session.IsStealthEnabled);
            await recording.ToggleAsync();
            Assert.Equal(1, fake.Stops);
        }
        finally
        {
            chooser.Close();
            await recording.FinishAsync();
        }
    });

    [Fact]
    public Task OpenHistoryShowsRecordingOnlyAfterStop() => UiThread.Run(async () =>
    {
        EnsureAppResources();
        var (session, _, _) = CreateSession();
        var folder = Directory.CreateTempSubdirectory("capt-live-history-");
        var recording = new RecordingSession(new FakeRecording().Start, folder.FullName, listSources: () => [FakeRecording.Source]);
        var panel = new HistoryPanel { Live = recording, MusicFolder = folder.FullName, DataContext = session };
        try
        {
            folder.CreateSubdirectory("Capt");
            recording.Configure(FakeRecording.Source, "ru");
            await recording.ExecuteAsync();
            File.WriteAllText(Path.ChangeExtension(recording.ActiveWav!, ".txt"), "Финальная фраза");
            panel.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            Assert.Empty(panel.Entries.Items);
            await recording.ExecuteAsync();
            await panel.Loading;
            Assert.Single(panel.Entries.Items.Cast<RecordingEntry>());
            Assert.Equal("Финальная фраза", panel.Preview.Text);
        }
        finally
        {
            panel.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            await recording.FinishAsync();
            folder.Delete(recursive: true);
        }
    });

    [Fact]
    public async Task HistoryDisplaysOriginalAndSavesAnalysisBesideSelectedRecording()
    {
        await UiThread.Run(async () =>
        {
            EnsureAppResources();
            var (session, settings, client) = CreateSession();
            using var ticker = new TickerPresenter(session);
            var fake = new FakeRecording();
            var recording = new RecordingSession(fake.Start, listSources: () => [FakeRecording.Source]);
            var window = new WorkspaceWindow(session, new NoCommands(), settings, ticker, recording) { Width = 820, Height = 560 };
            var folder = Directory.CreateTempSubdirectory("capt-history-render-");
            try
            {
                var panel = window.History;
                panel.MusicFolder = folder.FullName;
                window.TranscriptionTab.IsSelected = true;
                Assert.False(window.SendTranscriptButton.IsEnabled);
                recording.Configure(FakeRecording.Source, "ru");
                await recording.ExecuteAsync();
                fake.Publish!(FakeRecording.Phrase);
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                Assert.Contains(FakeRecording.Phrase.Text, window.Transcription.Transcript.Text);
                await recording.ExecuteAsync();
                Render(window, "transcript-narrow.png");
                Assert.True(window.SendTranscriptButton.IsEnabled);
                Assert.Equal(4, window.TemplatePicker.Items.Count);
                window.TemplatePicker.SelectedIndex = 2;
                Assert.Equal("lecture", session.SelectedTemplate.Id);
                window.HistoryTab.IsSelected = true;
                Render(window, "history-empty.png");
                Assert.Empty(panel.Entries.Items);
                var capt = folder.CreateSubdirectory("Capt");
                var stem = Path.Combine(capt.FullName, "2026-12-16_12-20-10_123_5555");
                File.WriteAllText(stem + ".txt", "[00:01] Как найти кратчайший путь?\n[00:05] Начнём с поиска в ширину.");
                File.WriteAllText(stem + ".live.txt", "[00:01] Исходный текст");
                var old = folder.CreateSubdirectory("LoopbackLab/2026-11-28_16-30-10");
                File.WriteAllText(Path.Combine(old.FullName, "Player_5.txt"), "Предыдущая лекция");
                panel.Refresh();
                await panel.Loading;
                Render(window, "history-main.png");
                Assert.Equal(2, panel.TemplatePicker.SelectedIndex);
                panel.TemplatePicker.SelectedIndex = 3;
                Assert.Equal("meeting", session.SelectedTemplate.Id);
                Assert.Equal(2, panel.Entries.Items.Count);
                Assert.Equal(2, panel.Versions.Items.Count);
                Assert.Contains("кратчайший путь", panel.Preview.Text);
                Assert.Null(session.Answer);
                Assert.True(panel.Analyze.IsEnabled);
                panel.Versions.SelectedIndex = 1;
                await panel.Loading;
                Assert.Contains("Исходный текст", panel.Preview.Text);
                var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                session.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(session.IsIdle) && session.IsIdle) finished.TrySetResult();
                };
                client.Response = Task.FromResult("## Поиск в ширину\n\n- Кратчайший путь в невзвешенном графе.");
                panel.Analyze.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await panel.Loading;
                Render(window, "history-summary.png");
                Assert.Equal(3, panel.Versions.Items.Count);
                // The history shows the file itself, with its Markdown.
                Assert.Contains("## Поиск в ширину", panel.Preview.Text);
                Assert.False(panel.Analyze.IsEnabled);
                Assert.Equal(Visibility.Collapsed, panel.FormatRow.Visibility);
                Assert.True(panel.Export.IsEnabled);
                Assert.True(File.Exists(session.SavedSummary));
                panel.Entries.SelectedIndex = 1;
                await panel.Loading;
                Assert.Equal("Предыдущая лекция", panel.Preview.Text);
                Assert.True(panel.Analyze.IsEnabled);
            }
            finally
            {
                await recording.FinishAsync();
                window.Close();
                folder.Delete(recursive: true);
            }
            return true;
        });
    }

    private static readonly string OutputDirectory =
        Path.Combine(Path.GetTempPath(), "capt-window-renders");

    [Fact]
    public Task BufferTabPreviewsRemovesAndClearsAtMinimumWidth() => UiThread.Run(async () =>
    {
        EnsureAppResources();
        var (session, settings, _) = CreateSession();
        using var ticker = new TickerPresenter(session);
        var recording = new RecordingSession(settings: settings);
        var window = new WorkspaceWindow(session, new NoCommands(), settings, ticker, recording) { Width = 820, Height = 560 };
        try
        {
            await session.CaptureAsync(false);
            await session.CaptureAsync(false);
            var entry = RecordingEntry.FromCapt(Path.Combine(Path.GetTempPath(), "2026-12-19_12-20-10_123_5555.wav"));
            session.BufferTranscript(new(entry, "Как найти кратчайший путь в графе?", Interval: new(65, 182.3)));
            window.BufferTab.IsSelected = true;
            var panel = window.Attachments;
            Render(window, "buffer-images.png");
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            Assert.Equal(3, panel.Items.Items.Count);
            Assert.NotNull(panel.Preview.Source);
            Assert.True(panel.Send.IsEnabled);
            panel.Items.SelectedIndex = 2;
            Render(window, "buffer-text.png");
            Assert.Contains("00:01:05 – 00:03:02", panel.Description.Text);
            Assert.Contains("кратчайший путь", panel.TextPreview.Text);
            panel.Remove.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert.Empty(session.Buffer.Transcripts);
            Assert.Contains("Ctrl+Alt+I", panel.EmptyHint.Text);
            Assert.NotNull(AppController.ReadClipboardAttachment(session, () => ""));
            Assert.DoesNotContain("private", AppController.ReadClipboardAttachment(session,
                () => throw new System.Runtime.InteropServices.COMException("private"))!);
            Assert.Equal(2, panel.Items.Items.Count);
            const string text = "  display: grid;";
            Assert.Null(AppController.ReadClipboardAttachment(session, () => text));
            panel.Items.SelectedIndex = 2;
            Assert.Contains("буфера обмена", panel.Title.Text);
            Assert.Equal(text, panel.TextPreview.Text);
            panel.Remove.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert.Empty(session.Buffer.Texts);
            Assert.Equal(2, panel.Items.Items.Count);
            panel.Clear.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert.True(session.HasAttachments);
            panel.Clear.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Render(window, "buffer-empty.png");
            Assert.False(session.HasAttachments);
            Assert.Null(panel.Preview.Source);
            Assert.False(panel.Send.IsEnabled);
            Assert.Equal(Visibility.Visible, panel.Empty.Visibility);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task BufferTabTracksRecognitionQueueAndAnswerSeparatelyFromNewAttachments() => UiThread.Run(async () =>
    {
        EnsureAppResources();
        var (session, settings, client) = CreateSession();
        using var ticker = new TickerPresenter(session);
        var window = new WorkspaceWindow(session, new NoCommands(), settings, ticker, new RecordingSession(settings: settings));
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mark = new TaskCompletionSource<SpeechFragment>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await session.LoadApiKeyIfNeededAsync();
            window.BufferTab.IsSelected = true;
            Render(window, "buffer-ready.png");
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            var panel = window.Attachments;
            client.Response = answer.Task;
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = session.FlushAsync(session.ManualTarget, () => started.SetResult(), pending: mark.Task);
            Assert.Contains("до метки", panel.Progress.Text);
            await session.CaptureAsync(false);
            var second = session.FlushAsync(session.ManualTarget, () => { });
            Assert.Contains("очереди", panel.ProgressDetail.Text);
            await session.CaptureAsync(false);
            mark.SetResult(new("Фрагмент"));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("Ожидаем ответ", panel.Progress.Text);
            Assert.Single(panel.Items.Items.Cast<object>());
            answer.SetResult("готово");
            await Task.WhenAll(first, second);
            Assert.Equal("Ответ готов", panel.Progress.Text);
            Assert.True(panel.Send.IsEnabled);
            Assert.Single(session.Buffer.Screenshots);
        }
        finally
        {
            mark.TrySetCanceled();
            answer.TrySetCanceled();
            window.Close();
        }
    });

    [Fact]
    public Task BufferTabShowsPendingRecognitionAndExcludesItBeforeCompletion() => UiThread.Run(async () =>
    {
        EnsureAppResources();
        var (session, settings, _) = CreateSession();
        using var ticker = new TickerPresenter(session);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeRecording { FinalResult = gate };
        var recording = new RecordingSession(fake.Start, settings: settings, listSources: () => [FakeRecording.Source]);
        using var analysis = new RecordingAnalysis(session, recording, () => { });
        var window = new WorkspaceWindow(session, new NoCommands(), settings, ticker, recording);
        try
        {
            window.BufferTab.IsSelected = true;
            var panel = window.Attachments;
            recording.Configure(FakeRecording.Source, "ru");
            await recording.ToggleAsync();
            var stop = recording.ToggleAsync();
            Render(window, "buffer-pending.png");
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            Assert.Contains("Распознаю", panel.RecordingInfo.Text);
            Assert.Equal(Visibility.Visible, panel.Exclude.Visibility);
            panel.Exclude.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert.Equal(Visibility.Collapsed, panel.Exclude.Visibility);
            gate.SetResult(true);
            await stop;
            Assert.False(panel.Send.IsEnabled);
            Assert.Empty(panel.Items.Items);
            Assert.True(recording.HasTranscript);
        }
        finally
        {
            gate.TrySetResult(true);
            await recording.FinishAsync();
            window.Close();
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MicaTracksThemeAndTransparencyWithoutRecreatingWindows(bool stealth) => UiThread.Run(async () =>
    {
        EnsureAppResources();
        var (session, settings, _) = CreateSession(stealth);
        bool dark = false, contrast = false, transparency = true;
        using var themes = new ThemeManager(settings.Current, () => dark, () => contrast, () => transparency);
        using var ticker = new TickerPresenter(session);
        var recording = new RecordingSession(settings: settings);
        var workspace = new WorkspaceWindow(session, new NoCommands(), settings, ticker, recording);
        var windows = new CaptWindow[]
        {
            workspace, new SettingsWindow(session, settings, recording, new GlobalShortcuts(new TestHotkeys())),
            new ShortcutGuideWindow(settings), new LiveTranscriptWindow(recording, settings)
        };
        var supported = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);
        var quitting = CaptWindow.IsQuitting;
        try
        {
            session.Prompt = "Черновик";
            foreach (var window in windows)
            {
                Assert.Equal(0, new WindowInteropHelper(window).Handle);
                window.ShowActivated = window.ShowInTaskbar = false;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = -20000;
                Assert.True(WindowPrivacy.Current.TryShow(window));
            }
            await System.Windows.Threading.Dispatcher.Yield();
            var handles = windows.Select(w => new WindowInteropHelper(w).Handle).ToArray();
            Check(supported);
            workspace.Hide();
            dark = true;
            themes.Refresh();
            Assert.True(WindowPrivacy.Current.TryShow(workspace));
            Check(supported);
            transparency = false;
            themes.Refresh();
            Check(false);
            transparency = true;
            themes.Refresh();
            Check(supported);
            contrast = true;
            themes.Refresh();
            Check(false);
            contrast = false;
            themes.Refresh();
            Check(supported);
            Assert.Equal("Черновик", workspace.PromptBox.Text);

            void Check(bool active)
            {
                foreach (var (window, hwnd) in windows.Zip(handles))
                {
                    Assert.Equal(hwnd, new WindowInteropHelper(window).Handle);
                    Assert.Equal(dark && !contrast, ThemeManager.GetDarkCaption(window));
                    Assert.Equal(active, window.MicaActive);
                    if (active)
                    {
                        Assert.Same(Brushes.Transparent, window.Background);
                        Assert.Equal(0, HwndSource.FromHwnd(hwnd).CompositionTarget.BackgroundColor.A);
                        Assert.Equal(0, Native.DwmGetWindowAttribute(hwnd, Native.DwmSystemBackdropType, out int type, sizeof(int)));
                        Assert.Equal(Native.DwmBackdropMainWindow, type);
                    }
                    else Assert.Same(window.FindResource("PanelBrush"), window.Background);
                }
            }
        }
        finally
        {
            CaptWindow.IsQuitting = true;
            foreach (var window in windows) window.Close();
            CaptWindow.IsQuitting = quitting;
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ThemeChangesOpenWindowsWithoutResettingInputs(bool stealth) => UiThread.Run(async () =>
    {
        EnsureAppResources();
        var (session, settings, _) = CreateSession(stealth);
        bool windowsDark = false, highContrast = false;
        using var themes = new ThemeManager(settings.Current, () => windowsDark, () => highContrast, () => false);
        using var ticker = new TickerPresenter(session);
        var recording = new RecordingSession(settings: settings);
        var workspace = new WorkspaceWindow(session, new NoCommands(), settings, ticker, recording);
        var window = new SettingsWindow(session, settings, recording, new GlobalShortcuts(new TestHotkeys()));
        var live = new LiveTranscriptWindow(recording, settings);
        window.ThemeChanged += themes.Refresh;
        try
        {
            Assert.True(window.SystemTheme.IsChecked);
            await session.LoadApiKeyIfNeededAsync();
            await session.CaptureAsync(false);
            session.Prompt = "Сохрани этот вопрос";
            Render(workspace, "theme-workspace-light.png");
            var preview = workspace.PreviewImage.Source;
            var light = workspace.PromptBox.Background;
            window.AppearanceTab.IsSelected = true;
            Render(window, "theme-auto.png");
            window.DarkTheme.IsChecked = true;
            Assert.Equal(AppTheme.Dark, settings.Current.Theme);
            Render(window, "theme-dark.png");
            Assert.True(ThemeManager.GetDarkCaption(window));
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            Render(window, "theme-small.png");
            Assert.Equal(window.ProviderTab.TranslatePoint(new Point(), window).X,
                         window.AppearanceTab.TranslatePoint(new Point(), window).X);
            window.Width = 820;
            window.Height = 706;
            Render(workspace, "theme-workspace-dark.png");
            Assert.True(window.AppearanceTab.IsSelected);
            Assert.Equal("Сохрани этот вопрос", workspace.PromptBox.Text);
            Assert.Same(preview, workspace.PreviewImage.Source);
            Assert.NotEqual(light.ToString(), workspace.PromptBox.Background.ToString());
            Assert.Same(window.FindResource("TextBrush"), workspace.PromptBox.Foreground);
            Assert.Same(window.FindResource("PanelBrush"), window.Background);
            var dark = window.Background;
            window.ProviderTab.IsSelected = true;
            Render(window, "theme-provider-dark.png");
            Assert.NotNull(window.ProviderPicker.Template.FindName("PART_Popup", window.ProviderPicker));
            window.AppearanceTab.IsSelected = true;
            live.SetContent(null, new TextOutputSettings { TextOpacity = 7 });
            Render(live, "theme-transcript-dark.png");
            window.Hide();
            themes.Refresh();
            Assert.Same(dark, window.Background);
            window.SystemTheme.IsChecked = true;
            Render(window, "theme-system-light.png");
            Assert.False(ThemeManager.GetDarkCaption(window));
            Assert.NotEqual(dark.ToString(), window.Background.ToString());
            Assert.Equal(0.7, live.Transcript.Foreground.Opacity);
            Assert.Equal(live.Foreground.ToString(), live.Transcript.Foreground.ToString());
            windowsDark = true;
            themes.Refresh();
            Assert.Equal(dark.ToString(), window.Background.ToString());
            live.SetContent(null, new TextOutputSettings { Tint = TextTint.Amber, TextOpacity = 8 });
            var custom = live.Transcript.Foreground;
            window.LightTheme.IsChecked = true;
            Render(window, "theme-light.png");
            Assert.Same(custom, live.Transcript.Foreground);
            Assert.Equal(0.8, custom.Opacity);
            highContrast = true;
            themes.Refresh();
            Assert.Equal(SystemColors.WindowColor, ((SolidColorBrush)window.FindResource("CardBrush")).Color);
            Assert.Equal(AppTheme.Light, settings.Current.Theme);
            highContrast = false;
            themes.Refresh();
            Assert.Equal(light.ToString(), workspace.PromptBox.Background.ToString());
            Assert.Equal(stealth, settings.Current.StealthMode);
        }
        finally
        {
            window.Close();
            workspace.Close();
            live.Close();
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ProfileControlsRetainStateAndExplainErrorsAcrossThemes(bool stealth) => UiThread.Run(() =>
    {
        EnsureAppResources();
        var (session, settings, _) = CreateSession(stealth);
        bool dark = false, contrast = false;
        using var themes = new ThemeManager(settings.Current, () => dark, () => contrast);
        var window = new SettingsWindow(session, settings, new RecordingSession(settings: settings),
            new GlobalShortcuts(new TestHotkeys()));
        try
        {
            Render(window, "controls-provider.png");
            Assert.IsType<ScrollViewer>(window.KeyBox.Template.FindName("PART_ContentHost", window.KeyBox));
            window.Width = window.MinWidth;
            window.ProfilesTab.IsSelected = true;
            window.ReviewBox.IsChecked = false;
            window.NewName.Text = "  " + settings.Current.ActiveProfile.Name.ToUpperInvariant() + "  ";
            Render(window, "controls-light.png");
            var knob = Assert.IsType<Border>(window.ReviewBox.Template.FindName("Knob", window.ReviewBox));
            Assert.Equal(HorizontalAlignment.Left, knob.HorizontalAlignment);
            Assert.True(window.DuplicateName.IsVisible);
            Assert.Equal(window.DuplicateName.Text, AutomationProperties.GetHelpText(window.NewName));
            Assert.False(window.AddProfile.IsEnabled);
            Assert.Same(window.FindResource("ErrorBrush"), window.NewName.BorderBrush);
            foreach (Control control in new Control[] { window.ReviewBox, window.NewName, window.AddProfile, window.Profiles })
                Assert.Same(window.FindResource("KeyboardFocus"), control.FocusVisualStyle);

            dark = true;
            themes.Refresh();
            window.ReviewBox.IsChecked = true;
            Render(window, "controls-dark.png");
            Assert.Equal(HorizontalAlignment.Right, knob.HorizontalAlignment);
            Assert.Same(window.FindResource("OnAccentBrush"), knob.Background);
            Assert.Same(window.FindResource("ErrorBrush"), window.NewName.BorderBrush);
            var chrome = Assert.IsType<Border>(window.AddProfile.Template.FindName("Chrome", window.AddProfile));
            Assert.Same(window.FindResource("DisabledSurfaceBrush"), chrome.Background);
            contrast = true;
            themes.Refresh();
            window.ReviewBox.IsEnabled = false;
            Render(window, "controls-contrast.png");
            Assert.Equal(SystemColors.GrayTextColor, Assert.IsType<SolidColorBrush>(knob.Background).Color);
            window.NewName.Text = "  ";
            Assert.False(window.AddProfile.IsEnabled);
            Assert.False(window.DuplicateName.IsVisible);
            window.NewName.Text = "Новый профиль";
            Assert.True(window.AddProfile.IsEnabled);
            Assert.Empty(AutomationProperties.GetHelpText(window.NewName));
            Assert.Same(window.FindResource("ControlBorderBrush"), window.NewName.BorderBrush);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    // Exercise WPF's actual pressed state without moving the user's mouse or taking focus.
    private sealed class TestButton : Button
    {
        internal void Press(bool pressed) => IsPressed = pressed;
    }

    [Fact]
    public Task ButtonAndFocusStylesFollowThePalette() => UiThread.Run(() =>
    {
        EnsureAppResources();
        var (_, settings, _) = CreateSession();
        bool dark = false;
        using var themes = new ThemeManager(settings.Current, () => dark, () => false);
        var app = Application.Current;
        var button = new TestButton { Content = "Отмена", Style = (Style)app.FindResource(typeof(Button)) };
        var primary = new TestButton { Content = "Применить", Style = (Style)app.FindResource("AccentButton") };
        var focus = new Control { Style = button.FocusVisualStyle };
        var window = new Window
        {
            Width = 260, Height = 180, ShowInTaskbar = false, Style = (Style)app.FindResource("CaptWindow"),
            Content = new StackPanel
            {
                Margin = new Thickness(12),
                Children = { new Grid { Margin = new Thickness(0, 0, 0, 10), Children = { button, focus } }, primary }
            }
        };
        try
        {
            Render(window, "controls-focus.png");
            var ring = Assert.IsType<Border>(VisualTreeHelper.GetChild(focus, 0));
            Assert.Contains(button.Style.Triggers.OfType<Trigger>(), trigger => trigger.Property == UIElement.IsMouseOverProperty);
            foreach (var useDark in new[] { false, true })
            {
                dark = useDark;
                themes.Refresh();
                Assert.Same(app.FindResource("TextBrush"), ring.BorderBrush);
                button.Press(true);
                primary.Press(true);
                Render(window, dark ? "controls-pressed-dark.png" : "controls-pressed-light.png");
                Assert.Same(app.FindResource("SelectionBrush"), button.Background);
                Assert.Same(app.FindResource("SelectedTextBrush"), button.Foreground);
                Assert.Same(app.FindResource("AccentPressedBrush"), primary.Background);
                Assert.Same(app.FindResource("OnAccentBrush"), primary.Foreground);
                button.Press(false);
                primary.Press(false);
                Assert.Same(app.FindResource("ControlBrush"), button.Background);
                Assert.Same(app.FindResource("AccentBrush"), primary.Background);
            }
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public async Task WorkspaceStates()
    {
        await UiThread.Run(async () =>
        {
            EnsureAppResources();
            var (session, settings, client) = CreateSession();
            using var ticker = new TickerPresenter(session);
            var window = new WorkspaceWindow(session, new NoCommands(), settings, ticker, new RecordingSession());
            Render(window, "workspace-empty.png");
            Assert.Equal(Visibility.Visible, window.EmptyPanel.Visibility);
            Assert.False(window.SendButton.IsEnabled);

            await session.LoadApiKeyIfNeededAsync();
            await session.CaptureAsync(false);
            session.Prompt = "Что здесь происходит?";
            session.SaveSystemPrompt(new SystemPrompt { Name = "Кратко", Text = "Отвечай кратко." });
            await session.SendAsync();
            Render(window, "workspace-answer.png");
            Assert.Equal(Visibility.Visible, window.PreviewImage.Visibility);
            Assert.Equal(session.Answer, window.Result.Body.Text);
            Assert.Contains("«Кратко»", window.PromptHint.Text);

            client.Fail = true;
            await session.SendAsync();
            Render(window, "workspace-error.png");
            Assert.Equal("Ошибка", window.Result.Status.Text);
            Assert.Equal(session.ErrorMessage, window.Result.Body.Text);
            window.Close();
            return true;
        });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ProgressCancellationAndRetryInAnswerWindow(bool screenshot, bool allowSplitting)
    {
        await UiThread.Run(async () =>
        {
            EnsureAppResources();
            var (session, settings, client) = CreateSession();
            await session.LoadApiKeyIfNeededAsync();
            using var ticker = new TickerPresenter(session);
            var window = new AnswerWindow(session, settings, ticker) { Width = 280, Height = 160 };
            var view = Assert.IsType<AnswerView>(window.Content);
            try
            {
                client.Response = new TaskCompletionSource<string>().Task;
                session.AllowTranscriptSplitting = allowSplitting;
                if (screenshot) await session.CaptureAsync(false);
                var running = screenshot ? session.SendAsync() : session.SendTranscriptAsync(new string('а', 16000));
                var source = screenshot ? "screenshot" : allowSplitting ? "transcript-parts" : "transcript";
                Render(window, $"{source}-progress.png");
                Assert.Equal(allowSplitting ? "Часть 1 из 2…" : "Ожидаем ответ OpenRouter…", view.Status.Text);
                Assert.Equal(Visibility.Visible, view.CancelAnalysisButton.Visibility);
                view.CancelAnalysisButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await running.WaitAsync(TimeSpan.FromSeconds(5));
                Render(window, $"{source}-cancelled.png");
                Assert.Equal("Запрос отменён", view.Status.Text);
                Assert.Equal(Visibility.Visible, view.RetryAnalysisButton.Visibility);
                Assert.Equal(Visibility.Collapsed, view.CancelAnalysisButton.Visibility);
                client.Response = Task.FromResult("Конспект");
                view.RetryAnalysisButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                window.UpdateLayout();
                Assert.Equal("Конспект", view.Body.Text);
                Assert.Equal(Visibility.Collapsed, view.RetryAnalysisButton.Visibility);
            }
            finally { window.Close(); }
            return true;
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task FallbackConfirmationAndRetryControls(bool stealth) => UiThread.Run(async () =>
    {
        EnsureAppResources();
        var (session, settings, client) = CreateSession(stealth);
        var recording = new RecordingSession(settings: settings);
        using var ticker = new TickerPresenter(session);
        var answer = new AnswerWindow(session, settings, ticker) { Width = 280, Height = 160 };
        var view = Assert.IsType<AnswerView>(answer.Content);
        var prepared = 0;
        using var analysis = new RecordingAnalysis(session, recording, () => prepared++);
        try
        {
            await session.LoadApiKeyIfNeededAsync();
            session.Prompt = "private question";
            client.Fail = true;
            await session.CaptureAsync(false);
            await session.SendAsync();
            Assert.False(analysis.CanRetryWithFallback);
            session.FallbackModel = "other/model";
            Assert.True(analysis.CanRetryWithFallback);
            if (!stealth)
            {
                Render(answer, "fallback-compact.png");
                Assert.True(view.FallbackButton.IsVisible);
                Assert.True(view.RetryAnalysisButton.IsVisible);
                Assert.True(view.Body.ActualHeight > 15);
                Assert.Equal(view.FallbackButton.TranslatePoint(new Point(), view).Y,
                    view.RetryAnalysisButton.TranslatePoint(new Point(), view).Y);
            }

            await analysis.RetryWithFallbackAsync(offer =>
            {
                var dialog = PrivateDialog.CreateFallbackDialog(stealth ? null : answer, offer);
                try
                {
                    Render(dialog, "fallback-confirm.png");
                    var panel = Assert.IsType<System.Windows.Controls.StackPanel>(dialog.Content);
                    var scroll = Assert.IsType<System.Windows.Controls.ScrollViewer>(panel.Children[0]);
                    var text = WindowlessPage.TextOf(Assert.IsType<System.Windows.Controls.TextBlock>(scroll.Content));
                    Assert.Contains("other/model", text);
                    Assert.Contains(session.Model, text);
                    Assert.Contains("платным", text);
                    Assert.DoesNotContain("private", text);
                    Assert.DoesNotContain("sk-test", text);
                    Assert.False(dialog.ShowInTaskbar);
                    var buttons = Assert.IsType<System.Windows.Controls.StackPanel>(
                        Assert.IsType<System.Windows.Controls.Border>(panel.Children[1]).Child);
                    var cancel = Assert.IsType<System.Windows.Controls.Button>(buttons.Children[0]);
                    Assert.True(cancel.IsDefault && cancel.IsCancel);
                }
                finally { dialog.Close(); }
                return false;
            });
            Assert.Equal(0, prepared);
            Assert.True(session.CanRetryAnalysis);
            client.Fail = false;
            await analysis.RetryWithFallbackAsync(_ => true);
            Assert.Equal(1, prepared);
            Assert.Equal("other/model", session.Result?.Model);
            Assert.False(analysis.CanRetryWithFallback);
            Assert.False(view.FallbackButton.IsVisible);
        }
        finally { answer.Close(); }
    });

    [Fact]
    public async Task CompactAnswerShowsProgressLongTextErrorAndRetry()
    {
        await UiThread.Run(async () =>
        {
            EnsureAppResources();
            var (session, settings, client) = CreateSession();
            using var ticker = new TickerPresenter(session);
            var window = new AnswerWindow(session, settings, ticker);
            var view = Assert.IsType<AnswerView>(window.Content);
            Render(window, "answer-empty.png");
            try
            {
                Assert.True(window.ShowInTaskbar);
                Assert.Equal("Ожидание снимка", view.Status.Text);
                await session.LoadApiKeyIfNeededAsync();
                await session.CaptureAsync(false);
                Assert.Equal("Снимок готов к отправке", view.Status.Text);

                var pending = new TaskCompletionSource<string>();
                client.Response = pending.Task;
                var sending = session.SendAsync();
                Assert.Equal("Ожидаем ответ OpenRouter…", view.Status.Text);
                var answer = string.Join("\n", Enumerable.Range(1, 120).Select(i => $"Строка {i}"));
                pending.SetResult(answer);
                await sending;
                window.UpdateLayout();
                Assert.Equal("Ответ готов", view.Status.Text);
                Assert.Equal(answer, view.Body.Text);
                Assert.True(view.Body.ExtentHeight > view.Body.ViewportHeight);
                view.Body.ScrollToEnd();
                window.UpdateLayout();
                Assert.True(view.Body.VerticalOffset > 0);

                pending = new TaskCompletionSource<string>();
                client.Response = pending.Task;
                sending = session.SendAsync();
                Assert.Empty(view.Body.Text);
                pending.SetException(new ProviderException("Ключ отклонён"));
                await sending;
                Assert.Equal("Ошибка", view.Status.Text);
                Assert.Equal("Ключ отклонён", view.Body.Text);

                window.Hide();
                client.Response = Task.FromResult("Второй ответ");
                await session.SendAsync();
                Render(window, "answer-retry.png");
                Assert.Equal("Ответ готов", view.Status.Text);
                Assert.Equal("Второй ответ", view.Body.Text);
                Assert.Equal(0d, view.Body.VerticalOffset);
            }
            finally
            {
                window.Close();
            }
            return true;
        });
    }

    [Fact]
    public async Task CursorHintAndTickerReadCurrentAnswer()
    {
        await UiThread.Run(async () =>
        {
            EnsureAppResources();
            var (session, settings, client) = CreateSession();
            using var ticker = new TickerPresenter(session);
            var window = new AnswerWindow(session, settings, ticker);
            var view = Assert.IsType<AnswerView>(window.Content);
            Render(window, "answer-readers.png");
            static void Click(System.Windows.Controls.Button button) =>
                button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            try
            {
                await session.LoadApiKeyIfNeededAsync();
                await session.CaptureAsync(false);
                client.Response = Task.FromResult(string.Join("\n", Enumerable.Range(1, 90).Select(i => $"Строка {i}")));
                await session.SendAsync();
                window.UpdateLayout();
                Click(view.HintButton);
                var reader = Assert.IsType<LineReaderWindow>(view.Reader);
                Assert.True(reader.IsVisible);
                Assert.Equal("Строка 1", reader.HintText.Text);
                Click(reader.NextLine);
                Assert.Equal("Строка 2", reader.HintText.Text);
                Click(reader.AutoPage);
                for (int i = 0; i < 40 && reader.HintText.Text == "Строка 2"; i++) await Task.Delay(100);
                Assert.Equal("Строка 3", reader.HintText.Text);
                Click(reader.PrevLine);
                Assert.Equal("Автолистание", reader.AutoPage.Content);
                reader.Close();
                Click(view.HintButton);
                reader = Assert.IsType<LineReaderWindow>(view.Reader);
                Assert.Equal("Строка 2", reader.HintText.Text);
                Click(reader.PrevLine);
                Assert.False(reader.PrevLine.IsEnabled);

                Click(view.TickerButton);
                var strip = Assert.IsType<TickerWindow>(ticker.Window);
                Assert.True(strip.IsVisible && strip.ShowInTaskbar);
                strip.UpdateLayout();
                Assert.Equal(SystemParameters.WorkArea.Right - 8, strip.Left + strip.ActualWidth, 0);
                Assert.Equal(SystemParameters.WorkArea.Bottom - 8, strip.Top + strip.ActualHeight, 0);
                Assert.Contains("Строка 1 Строка 2", strip.TickerText.Text);
                Click(view.TickerButton);
                Assert.Same(strip, ticker.Window);
                for (int i = 0; i < 60 && strip.Track.HorizontalOffset == 0; i++) await Task.Delay(50);
                Assert.True(strip.Track.HorizontalOffset > 0);
                Click(strip.PauseButton);
                Assert.Equal("Продолжить", strip.PauseButton.Content);
                // The last step before the pause moves the text only with the next layout.
                strip.UpdateLayout();
                var paused = strip.Track.HorizontalOffset;
                await Task.Delay(120);
                Assert.Equal(paused, strip.Track.HorizontalOffset);
                Click(strip.PauseButton);
                Assert.Equal("Пауза", strip.PauseButton.Content);
                Click(strip.Faster);
                Assert.Equal(48, settings.Current.AnswerOutput.StatusItemScrollSpeed);
                Click(strip.Slower);
                Assert.Equal(42, session.TickerSpeed);

                client.Response = Task.FromResult("Новый ответ");
                await session.SendAsync();
                Assert.Null(view.Reader);
                Assert.Null(ticker.Window);
                Assert.False(strip.IsVisible);
            }
            finally { window.Close(); }
            return true;
        });
    }

    [Fact]
    public async Task TickerWindowRunsOnceAndKeepsSpeed()
    {
        await UiThread.Run(async () =>
        {
            EnsureAppResources();
            var (session, settings, client) = CreateSession();
            using var ticker = new TickerPresenter(session);
            var window = new AnswerWindow(session, settings, ticker);
            var view = Assert.IsType<AnswerView>(window.Content);
            Render(window, "answer-autoscroll.png");
            try
            {
                Assert.Equal(42, session.TickerSpeed);
                session.TickerSpeed = 120;
                Assert.Equal(96, settings.Current.AnswerOutput.StatusItemScrollSpeed);
                session.TickerSpeed = 0;
                Assert.Equal(12, session.TickerSpeed);
                session.TickerSpeed = 96;
                client.Response = Task.FromResult("Одна строка");
                await session.LoadApiKeyIfNeededAsync();
                await session.CaptureAsync(false);
                await session.SendAsync();
                // Outside Stealth Mode the ticker window opens only on request; Stealth uses the Capt button.
                await Task.Delay(300);
                Assert.Null(ticker.Window);
                ticker.Open();
                Assert.True(ticker.Window?.IsVisible);
                for (var n = 0; n < 40 && ticker.Window is not null; n++) await Task.Delay(100);
                Assert.Null(ticker.Window);
            }
            finally { window.Close(); }
            return true;
        });
    }

    [Fact]
    public Task ProfileEditorSharesSourcesWithRecordingAndPreservesNormalMode() => UiThread.Run(async () =>
    {
        EnsureAppResources();
        var (session, settings, _) = CreateSession();
        var fake = new FakeRecording();
        var recording = new RecordingSession(fake.Start, settings: settings, listSources: () => [FakeRecording.Source]);
        var panel = new TranscriptionPanel();
        panel.Attach(recording);
        var window = new SettingsWindow(session, settings, recording, new GlobalShortcuts(new TestHotkeys()));
        try
        {
            await session.LoadApiKeyIfNeededAsync();
            window.EnterStealth += session.ToggleStealth;
            window.ProfilesTab.IsSelected = true;
            Render(window, "settings-profiles.png");
            var first = settings.Current.ActiveProfile;
            Assert.False(window.DeleteProfile.IsEnabled);
            Assert.False(window.AnalyzeBox.IsChecked);
            Assert.False(window.AutoScreenshotsBox.IsChecked);
            Assert.Equal(5, window.ScreenshotLimitPicker.SelectedItem);
            Assert.False(window.ReviewBox.IsChecked);
            window.ReviewBox.IsChecked = true;
            window.ReviewBox.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.CheckBox.ClickEvent));
            Assert.True(settings.Current.ReviewProfileOnEntry);
            window.NewName.Text = " основной ";
            Assert.False(window.AddProfile.IsEnabled);
            window.NewName.Text = "Лекции";
            Assert.True(window.AddProfile.IsEnabled);
            window.AddProfile.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var lectures = settings.Current.ActiveProfile;
            Assert.Equal("Лекции", lectures.Name);
            window.AutoScreenshotsBox.IsChecked = true;
            window.AutoScreenshotsBox.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.CheckBox.ClickEvent));
            window.ScreenshotLimitPicker.SelectedItem = 8;
            Assert.True(lectures.AutoSendScreenshots);
            Assert.Equal(8, lectures.ScreenshotLimit);
            Assert.Equal(AfterStopAction.SaveOnly, lectures.AfterStop);
            window.Picker.Source.SelectedIndex = 0;
            window.Picker.LanguagePicker.SelectedValue = "auto";
            Assert.Same(FakeRecording.Source, panel.Picker.Source.SelectedItem);
            Assert.Equal("auto", panel.Picker.LanguagePicker.SelectedValue);
            Assert.Equal("Player", lectures.ProcessName);
            Assert.Equal("auto", lectures.Language);
            window.TextProvider.SelectedItem = ApiProvider.Gemini;
            window.TextTemplate.SelectedValue = "lecture";
            window.LiveTarget.SelectedValue = TextDestination.Overlay;
            window.AnswerTarget.SelectedValue = TextDestination.Window;
            window.LiveStyle.Tint.SelectedValue = TextTint.Mint;
            window.LiveStyle.SizePicker.SelectedItem = 17;
            window.LiveStyle.Alpha.Value = 6;
            window.LiveStyle.Position.SelectedValue = AnswerCorner.TopLeft;
            window.AnswerStyle.Tint.SelectedValue = TextTint.Amber;
            Assert.Equal(17, lectures.TranscriptOutput.FontSize);
            Assert.Equal(6, lectures.TranscriptOutput.TextOpacity);
            Assert.Equal("TopLeft", lectures.TranscriptOutput.Corner);
            Assert.Null(lectures.AnswerOutput.TextOpacity);
            Assert.Equal(TextTint.Amber, lectures.AnswerOutput.Tint);
            window.AnalyzeBox.IsChecked = true;
            window.AnalyzeBox.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.CheckBox.ClickEvent));
            Assert.Equal(AfterStopAction.SaveAndAnalyze, lectures.AfterStop);
            Assert.Equal(ApiProvider.Gemini, lectures.TranscriptProvider);
            Assert.Equal(ApiProvider.OpenRouter, session.Provider);
            Assert.Equal("default", session.SelectedTemplate.Id);
            window.Profiles.SelectedItem = first;
            Assert.False(window.AutoScreenshotsBox.IsChecked);
            Assert.Equal(5, window.ScreenshotLimitPicker.SelectedItem);
            Assert.Null(recording.Source);
            Assert.False(window.AnalyzeBox.IsChecked);
            Assert.Equal("ru", recording.Language);
            window.Profiles.SelectedItem = lectures;
            Assert.True(window.AutoScreenshotsBox.IsChecked);
            Assert.Equal(8, window.ScreenshotLimitPicker.SelectedItem);
            Assert.Same(FakeRecording.Source, recording.Source);
            Assert.Equal("lecture", window.TextTemplate.SelectedValue);
            Assert.Equal(TextDestination.Overlay, window.LiveTarget.SelectedValue);
            Assert.Equal(TextDestination.Window, window.AnswerTarget.SelectedValue);
            Assert.True(window.AnalyzeBox.IsChecked);
            Assert.Equal(TextTint.Mint, window.LiveStyle.Tint.SelectedValue);
            Assert.Equal(0.6, window.LiveStyle.Sample.Opacity);
            window.LiveStyle.BringIntoView();
            Render(window, "settings-lectures.png");
            await recording.ExecuteAsync();
            Assert.False(window.Profiles.IsEnabled);
            Assert.True(window.LiveTarget.IsEnabled);
            window.LiveTarget.SelectedValue = TextDestination.Window;
            Assert.Equal(TextDestination.Window, lectures.TranscriptOutput.Destination);
            window.AnswerTarget.SelectedValue = TextDestination.CursorCard;
            Assert.False(window.AnswerStyle.Position.IsEnabled);
            Assert.Equal(Visibility.Visible, window.CursorTextOptions.Visibility);
            window.AnswerStyle.Tint.SelectedValue = TextTint.Black;
            window.AnswerStyle.SizePicker.SelectedItem = 24;
            window.AnswerStyle.Alpha.Value = 7;
            window.CursorLines.SelectedItem = 6;
            window.CursorWidth.SelectedItem = 420;
            window.CursorSeconds.SelectedItem = 5;
            window.CursorX.SelectedItem = 12;
            window.CursorY.SelectedItem = 24;
            Assert.Equal(0.7, window.AnswerStyle.Sample.Opacity);
            Assert.Equal(TextTint.Black, lectures.AnswerOutput.CursorTint);
            Assert.Equal(24, lectures.AnswerOutput.CursorFontSize);
            Assert.Equal((6, 420, 5, 12, 24), (lectures.AnswerOutput.CursorLines, lectures.AnswerOutput.CursorWidth,
                lectures.AnswerOutput.CursorPageSeconds, lectures.AnswerOutput.CursorOffsetX, lectures.AnswerOutput.CursorOffsetY));
            Assert.Equal(4, first.AnswerOutput.CursorLines);
            window.AnswerTarget.SelectedValue = TextDestination.Window;
            Assert.Equal(Visibility.Collapsed, window.CursorTextOptions.Visibility);
            Assert.Equal(TextTint.Amber, window.AnswerStyle.Tint.SelectedValue);
            window.AnswerTarget.SelectedValue = TextDestination.CursorCard;
            Assert.Equal(24, window.AnswerStyle.SizePicker.SelectedItem);
            window.CursorTextOptions.BringIntoView();
            Render(window, "settings-cursor-text.png");
            Assert.Equal(AnswerVisibility.Manual, window.AnswerMode.SelectedValue);
            window.AnswerMode.SelectedValue = AnswerVisibility.Timed;
            window.AnswerDuration.SelectedItem = 7;
            Assert.Equal(7, lectures.AnswerSeconds);
            Assert.Equal(AnswerVisibility.Timed, lectures.ShowAnswers);
            Assert.False(window.CopyAnswers.IsChecked);
            window.CopyAnswers.IsChecked = true;
            window.CopyAnswers.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.True(lectures.CopyAnswers);
            Assert.False(first.CopyAnswers);
            var editor = window.CursorEditor;
            editor.Options.IsExpanded = true;
            window.UpdateLayout();
            editor.BringIntoView();
            Render(window, "settings-cursor.png");
            var width = window.Width;
            var height = window.Height;
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            window.UpdateLayout();
            window.CursorTextOptions.BringIntoView();
            Render(window, "settings-cursor-text-small.png");
            window.CopyAnswers.BringIntoView();
            Render(window, "settings-copy-small.png");
            window.Width = width;
            window.Height = height;
            Assert.Equal(0, fake.Stops);
            Assert.False(panel.Picker.IsEnabled);
            Assert.True(window.EnterButton.IsEnabled);
            window.EnterButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert.True(session.IsStealthEnabled);
            Assert.Equal(RecordingPhase.Recording, recording.Phase);
            await recording.ExecuteAsync();
            Assert.True(window.Profiles.IsEnabled);
            Assert.Null(session.Answer);
            session.ToggleStealth();
            window.ClearSource.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert.False(recording.CanExecute);
            Assert.Null(lectures.ProcessName);
            Assert.Equal("auto", recording.Language);
        }
        finally
        {
            await recording.FinishAsync();
            window.Close();
        }
    });

    private static void Press(Window window, System.Windows.Input.Key key) =>
        window.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(window)!, 0, key) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task FollowUpPickerSendsOnlyOnSelectionAndRejectsAnExpiredAnswer(bool stealth) => UiThread.Run(async () =>
    {
        EnsureAppResources();
        var (session, settings, client) = CreateSession(stealth);
        var window = new QuickPickWindow();
        using var ticker = new TickerPresenter(session);
        var answer = new AnswerWindow(session, settings, ticker, new NoCommands()) { Width = 280, Height = 160 };
        var settingsWindow = new SettingsWindow(session, settings, new RecordingSession(settings: settings),
            new GlobalShortcuts(new TestHotkeys())) { Width = 490, Height = 420 };
        try
        {
            await session.LoadApiKeyIfNeededAsync();
            session.Prompt = "private question";
            client.Response = Task.FromResult("private answer");
            await session.CaptureAsync(false);
            await session.SendAsync();
            if (!stealth)
            {
                Render(answer, "follow-up-compact.png");
                var view = Assert.IsType<AnswerView>(answer.Content);
                Assert.True(view.FollowUpButton.IsVisible);
                Assert.True(view.Body.ActualHeight > 15);
            }
            var menu = Assert.IsType<FollowUpMenu>(session.GetFollowUpMenu());
            var selected = new List<string>();
            Task? sending = null;
            QuickPickContent Build() => AppController.FollowUpChoices(session, menu, command =>
            {
                selected.Add(command.Name);
                sending = session.FollowUpAsync(menu.Id, command);
            });
            window.Load(CaptAction.PickFollowUp, Build);
            Render(window, "follow-up-picker.png");
            Assert.Equal(8, window.Choices.Count);
            Assert.Contains("платным", window.Hint.Text);
            Assert.DoesNotContain("private", window.Hint.Text);
            Press(window, System.Windows.Input.Key.Escape);
            Assert.Empty(selected);

            window.Load(CaptAction.PickFollowUp, Build);
            Render(window, "follow-up-picker.png");
            client.Response = Task.FromResult("simplified");
            Press(window, System.Windows.Input.Key.D3);
            await sending!;
            Assert.Equal(["Другой вариант"], selected);
            Assert.Equal("simplified", session.Answer);
            window.Load(CaptAction.PickFollowUp, Build);
            Assert.True(window.IsBlocked);
            Assert.False(window.Choose(0));
            Assert.Single(selected);
            session.ResetFollowUp();
            Assert.Equal("simplified", session.Answer);
            Assert.False(Assert.IsType<AnswerView>(answer.Content).FollowUpButton.IsVisible);

            settingsWindow.ProfilesTab.IsSelected = true;
            Render(settingsWindow, "follow-up-settings.png");
            settingsWindow.FollowUpEditor.BringIntoView();
            Render(settingsWindow, "follow-up-settings.png");
            Assert.Equal(8, settingsWindow.FollowUpList.Items.Count);
            Assert.True(settingsWindow.FollowUpList.IsVisible);
        }
        finally
        {
            settingsWindow.Close();
            answer.Close();
            window.Close();
        }
    });

    [Fact]
    public Task QuickPickChangesNothingUntilEnterOrADigitAndStaysReadOnlyWhileBlocked() => UiThread.Run(() =>
    {
        EnsureAppResources();
        var applied = new List<string>();
        string? blocked = null;
        var refreshes = 0;
        QuickPickContent Build() => new("Профиль", "Профиль задаёт источник и вывод текста.",
        [
            new("Основной", "chrome · Краткое резюме", true, () => applied.Add("Основной")),
            new("Лекции", null, false, () => applied.Add("Лекции")),
            new("Созвоны", "Teams · Итоги созвона", false, () => applied.Add("Созвоны"))
        ], blocked);
        var window = new QuickPickWindow();
        try
        {
            window.Load(CaptAction.PickProfile, Build, () => ++refreshes > 0);
            Render(window, "quick-pick.png");
            Assert.Equal(0, window.Selected);
            Assert.Equal(["1", "2", "3"], window.Choices.Select(c => c.Number));
            Press(window, System.Windows.Input.Key.Down);
            Assert.Equal(1, window.Selected);
            Press(window, System.Windows.Input.Key.End);
            Assert.Equal(2, window.Selected);
            Press(window, System.Windows.Input.Key.Home);
            Assert.Equal(0, window.Selected);
            Press(window, System.Windows.Input.Key.F5);
            Assert.Equal(1, refreshes);
            Press(window, System.Windows.Input.Key.Escape);
            Assert.False(window.IsVisible);
            Assert.Empty(applied);

            window.Load(CaptAction.PickProfile, Build);
            Render(window, "quick-pick.png");
            Press(window, System.Windows.Input.Key.D3);
            Assert.Equal(["Созвоны"], applied);
            Assert.False(window.IsVisible);

            window.Load(CaptAction.PickProfile, Build);
            Render(window, "quick-pick.png");
            Press(window, System.Windows.Input.Key.Down);
            Press(window, System.Windows.Input.Key.Enter);
            Assert.Equal(["Созвоны", "Лекции"], applied);

            blocked = "Идёт запись. Остановите её, чтобы сменить выбор.";
            window.Load(CaptAction.PickProfile, Build);
            Render(window, "quick-pick-blocked.png");
            Assert.True(window.IsBlocked);
            Assert.All(window.Choices, c => Assert.False(c.Enabled));
            Assert.Equal(blocked, window.Hint.Text);
            Press(window, System.Windows.Input.Key.D1);
            Press(window, System.Windows.Input.Key.Enter);
            Assert.True(window.IsVisible);
            Assert.Equal(2, applied.Count);

            // A recording that starts while the list is open blocks the choice already on screen.
            blocked = null;
            window.Load(CaptAction.PickProfile, Build);
            blocked = "Идёт запись.";
            Press(window, System.Windows.Input.Key.D2);
            Assert.Equal(2, applied.Count);
            Assert.True(window.IsBlocked);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task ShortcutEditorChangesOnlyOnSaveAndReportsConflicts() => UiThread.Run(async () =>
    {
        EnsureAppResources();
        var (session, settings, _) = CreateSession();
        var shortcuts = new GlobalShortcuts(new TestHotkeys());
        shortcuts.Start(false, _ => { }, _ => true);
        var window = new SettingsWindow(session, settings, new RecordingSession(settings: settings), shortcuts);
        window.HotkeysTab.IsSelected = true;
        var editor = window.Hotkeys;
        var command = ShortcutCommand.For(CaptAction.SendTranscript);
        try
        {
            Render(window, "hotkeys.png");
            Assert.Equal(ShortcutCommand.All.Count, editor.Rows.Items.Count);
            editor.Search.Text = "Ctrl + Alt + G";
            Assert.Single(editor.Rows.Items);
            editor.BeginEdit(command);
            editor.SetCandidate(new(ShortcutKey.B));
            Assert.False(editor.ApplyButton.IsEnabled);
            Assert.Contains("запись", editor.Feedback.Text);
            Render(window, "hotkeys-conflict.png");
            Assert.Same(window.FindResource("ErrorBrush"), editor.CaptureBox.BorderBrush);
            Assert.Equal(editor.Feedback.Text, AutomationProperties.GetHelpText(editor.CaptureBox));
            Assert.True(editor.ReassignButton.IsVisible);
            editor.ReassignButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            editor.Search.Clear();
            var recording = editor.Rows.Items.Cast<HotkeyEditor.Row>().Single(r => r.Command.Action == CaptAction.ToggleRecording);
            Assert.Null(recording.Key);
            editor.Discard();
            editor.BeginEdit(command);
            editor.SetCandidate(new(ShortcutKey.V));
            Assert.False(editor.ReassignButton.IsVisible);
            Assert.False(editor.ApplyButton.IsEnabled);
            editor.SetCandidate(new(ShortcutKey.F9));
            Assert.False(editor.ApplyButton.IsEnabled);
            editor.SetCandidate(new(ShortcutKey.F8, HotkeyModifiers.Shift));
            Assert.Empty(AutomationProperties.GetHelpText(editor.CaptureBox));
            Assert.True(editor.ApplyButton.IsEnabled);
            editor.ApplyButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert.Equal("Ctrl+Alt+G", settings.Current.Shortcuts.Label(CaptAction.SendTranscript));
            editor.SaveButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Assert.Equal("Shift+F8", shortcuts.ShortcutFor(CaptAction.SendTranscript));
            Assert.Contains("Shift+F8", session.ScreenshotHint);
            Assert.Equal("Ctrl+Alt+B", shortcuts.ShortcutFor(CaptAction.ToggleRecording));
            editor.Search.Clear();
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            Render(window, "hotkeys-small.png");
            Assert.Equal(0, editor.Scroller.ScrollableWidth);
            Assert.True(editor.Scroller.ScrollableHeight > 0);
            await Task.Yield();
        }
        finally
        {
            shortcuts.Stop();
            window.Close();
        }
    });

    [Fact]
    [Trait("Needs", "Models")]
    public Task CheckButtonProbesSyntheticImageShortcutsAndLocalWorker() => UiThread.Run(async () =>
    {
        EnsureAppResources();
        var (session, settings, _) = CreateSession();
        var window = new SettingsWindow(session, settings, new RecordingSession(settings: settings),
            new GlobalShortcuts(new TestHotkeys()));
        try
        {
            await session.LoadApiKeyIfNeededAsync();
            Render(window, "check-ready.png");
            window.CloudCheckButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            for (var i = 0; i < 700 && window.CloudCheckButton.Content as string == "Отменить"; i++)
                await Task.Delay(100);
            var report = window.CheckReport.Text;
            Assert.Contains("Клавиши", report);
            Assert.Contains("ответ за", report);
            Assert.Contains("Silero", report);
            Assert.Null(session.Result);
            Render(window, "check-ready.png");
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task LocalCheckReportsBusyKeysAndSkipsSpeechDuringRecording() => UiThread.Run(async () =>
    {
        EnsureAppResources();
        var (session, settings, client) = CreateSession(stealth: true);
        settings.Current.Shortcuts[ShortcutCommand.For(CaptAction.ToggleRecording)] = new(ShortcutKey.F9);
        var fake = new FakeRecording();
        var recording = new RecordingSession(fake.Start, listSources: () => [FakeRecording.Source], settings: settings);
        var window = new SettingsWindow(session, settings, recording, new GlobalShortcuts(new TestHotkeys()))
            { Width = 490, Height = 420 };
        var contacted = false;
        client.Stream = (_, _) => { contacted = true; return Task.FromResult("OK"); };
        try
        {
            await session.LoadApiKeyIfNeededAsync();
            recording.Configure(FakeRecording.Source, "ru");
            await recording.ToggleAsync();
            Render(window, "check-local.png");
            window.CheckButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            for (var i = 0; i < 100 && !window.CloudCheckButton.IsEnabled; i++) await Task.Delay(50);
            Assert.Contains("F9", window.CheckReport.Text);
            Assert.Contains("не проверялся", window.CheckReport.Text);
            Assert.Contains("пропущено", window.CheckReport.Text);
            Assert.False(contacted);
            Assert.Equal(0, fake.Stops);
            Render(window, "check-local.png");
        }
        finally
        {
            await recording.FinishAsync();
            window.Close();
        }
    });

    [Theory]
    [InlineData("hide")]
    [InlineData("model")]
    [InlineData("button")]
    public Task CheckButtonDiscardsLateResponse(string reason) => UiThread.Run(async () =>
    {
        EnsureAppResources();
        var (session, settings, client) = CreateSession();
        var window = new SettingsWindow(session, settings, new RecordingSession(settings: settings),
            new GlobalShortcuts(new TestHotkeys()));
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<string>();
        client.Stream = (_, token) => { started.SetResult(token); return late.Task; };
        try
        {
            await session.LoadApiKeyIfNeededAsync();
            Render(window, "check-start.png");
            window.CloudCheckButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (reason == "hide") window.Hide();
            else if (reason == "model") session.Model = "new-model";
            else window.CloudCheckButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            late.SetResult("late");
            for (var i = 0; i < 100 && !window.CheckButton.IsEnabled; i++) await Task.Delay(50);
            Assert.True(token.IsCancellationRequested);
            Assert.True(window.CheckButton.IsEnabled);
            Assert.Empty(window.CheckReport.Text);
            Assert.Null(session.Result);
        }
        finally { window.Close(); }
    });

    [Fact]
    public async Task SettingsAndGuide()
    {
        await UiThread.Run(async () =>
        {
            EnsureAppResources();
            var (session, settings, _) = CreateSession();
            session.SaveSystemPrompt(new SystemPrompt { Name = "Код", Text = "Объясняй код." });
            var window = new SettingsWindow(session, settings, new RecordingSession(settings: settings), new GlobalShortcuts(new TestHotkeys()));
            await session.LoadApiKeyIfNeededAsync();
            Render(window, "settings.png");
            Assert.False(window.AllowSplittingBox.IsChecked);
            window.AllowSplittingBox.IsChecked = true;
            Assert.True(settings.Current.AllowTranscriptSplitting);
            window.AllowSplittingBox.IsChecked = false;
            Assert.False(settings.Current.AllowTranscriptSplitting);
            Assert.Equal("Сохранить ключ", window.SaveKeyButton.Content);

            window.KeyBox.Password = "";
            Assert.Equal("Удалить ключ", window.SaveKeyButton.Content);
            Assert.True(session.CanSaveKey);

            window.FallbackModelBox.Text = "backup/model";
            Assert.Equal("backup/model", settings.Current.OpenRouterFallbackModel);
            window.ProviderPicker.SelectedItem = ApiProvider.Gemini;
            Assert.Equal(ApiProvider.Gemini, session.Provider);
            Assert.Empty(window.FallbackModelBox.Text);
            window.FallbackModelBox.Text = "second-model";
            Assert.Equal("second-model", settings.Current.GeminiFallbackModel);
            Assert.Equal("backup/model", settings.Current.OpenRouterFallbackModel);
            Assert.Equal(ChatCompletionClient.GeminiDefaultModel, window.ModelBox.Text);
            await session.CaptureAsync(false);
            for (var i = 0; i < 100 && session.IsUpdatingKey; i++) await Task.Delay(10);
            Assert.True(session.CanSend);
            await session.SendAsync();
            Assert.False(string.IsNullOrWhiteSpace(session.Answer));

            var guide = new ShortcutGuideWindow(settings);
            Render(guide, "guide-normal.png");
            guide.StealthTab.IsChecked = true;
            Render(guide, "guide-stealth.png");
            window.Close();
            guide.Close();
            return true;
        });
    }

    internal static (CaptureSession, MemorySettingsStore, FakeClient) CreateSession(bool stealth = false)
    {
        var settings = new MemorySettingsStore();
        settings.Current.StealthMode = stealth;
        var client = new FakeClient();
        var session = new CaptureSession(settings, new(new FakeKeys(), client), new(new FakeKeys(), new FakeClient()),
                                         new FakeCapture(), new NoPicker());
        return (session, settings, client);
    }

    internal static void EnsureAppResources()
    {
        if (Application.Current.Resources.Contains("CaptWindow")) return;
        Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Capt;component/Themes/Styles.xaml")
        });
    }

    private static void Render(Window window, string name)
    {
        CaptWindow.IsQuitting = true; // Lets the test close windows for real.
        window.ShowActivated = false;
        window.Left = -20000; // Keeps the window off the visible desktop.
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        Assert.True(Platform.WindowPrivacy.Current.TryShow(window));
        window.UpdateLayout();
        // The template root sits at the client origin, so content margins are kept.
        var content = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
        var dpi = VisualTreeHelper.GetDpi(window);
        var bitmap = new RenderTargetBitmap((int)(content.ActualWidth * dpi.DpiScaleX),
                                            (int)(content.ActualHeight * dpi.DpiScaleY),
                                            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var context = background.RenderOpen())
            // RenderTargetBitmap cannot include the DWM material behind WPF.
            context.DrawRectangle(window is CaptWindow { MicaActive: true }
                    ? (Brush)window.FindResource("PanelBrush") : window.Background ?? Brushes.White, null,
                                  new Rect(0, 0, content.ActualWidth, content.ActualHeight));
        bitmap.Render(background);
        bitmap.Render(content);
        Directory.CreateDirectory(OutputDirectory);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(OutputDirectory, name));
        encoder.Save(file);
    }

    private sealed class TestHotkeys : IHotkeyPlatform
    {
        public bool Register(int id, Hotkey key) => key.Key != ShortcutKey.F9;
        public void Unregister(int id) { }
        public bool AreModifiersDown(HotkeyModifiers modifiers) => false;
    }

    internal sealed class NoCommands : ICaptCommands
    {
        public void Perform(CaptAction action) { }
        public void ShowShortcutGuide() { }
        public void ShowAnswerWindow() { }
    }

    internal sealed class FakeKeys : IApiKeyStore
    {
        private string _key = "sk-test";
        public string Load() => _key;
        public void Save(string key) => _key = key;
    }

    internal sealed class FakeClient : IAnalysisClient
    {
        public bool Fail { get; set; }
        public Task<string>? Response { get; set; }
        /// <summary>Plays a provider that streams parts of its answer before it finishes.</summary>
        public Func<AnswerStream?, CancellationToken, Task<string>>? Stream { get; set; }

        public Task<string> AnalyzeTextAsync(string text, string? systemPrompt, string model, string apiKey,
                                            CancellationToken cancellationToken = default, AnswerOptions? options = null) =>
            Response?.WaitAsync(cancellationToken) ?? Task.FromResult("Ответ по расшифровке");

        public Task<string> AnalyzeAsync(byte[] jpeg, string prompt, string? systemPrompt, string model, string apiKey,
                                         CancellationToken cancellationToken = default, AnswerOptions? options = null) =>
            Stream is not null ? Stream(options?.Stream, cancellationToken) :
            Fail
                ? Task.FromException<string>(new ProviderException("OpenRouter отклонил ключ. Проверьте его в настройках Capt."))
                : Response?.WaitAsync(cancellationToken) ?? Task.FromResult("На снимке окно редактора кода с ошибкой компиляции в строке 42. " +
                                  "Компилятор не находит идентификатор, потому что переменная объявлена ниже.");
    }

    internal sealed class FakeCapture : IScreenCapture
    {
        public Task<Screenshot> TakeScreenshotAsync(CaptureRegion? region)
        {
            // A synthetic gradient instead of the real desktop.
            const int width = 640, height = 360;
            var pixels = new byte[width * height * 4];
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                pixels[i] = (byte)(x * 255 / width);
                pixels[i + 1] = (byte)(y * 255 / height);
                pixels[i + 2] = 180;
            }
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
            var encoder = new JpegBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return Task.FromResult(new Screenshot(stream.ToArray(), width, height));
        }
    }

    internal sealed class NoPicker : IRegionPicker
    {
        public Task<CaptureRegion?> SelectAsync(bool stealth, Action<bool> onDraggingChanged) =>
            Task.FromResult<CaptureRegion?>(null);
    }
}
