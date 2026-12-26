using System.Windows;
using System.Windows.Controls;
using Capt.App.Audio;
using Capt.App.UI;
using Capt.Core;
using static Capt.App.Tests.WindowlessPage;

namespace Capt.App.Tests;

public sealed class SettingsLayoutTests
{
    // Client areas of the default 820 × 706 window and of the smallest 680 × 500 one.
    private static readonly Size Normal = new(804, 667), Smallest = new(664, 461);

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    [InlineData("contrast")]
    public Task EverySectionFitsBothSizes(string palette) => UiThread.Run(async () =>
    {
        WindowRenderTests.EnsureAppResources();
        var (session, settings, _) = WindowRenderTests.CreateSession();
        using var themes = new ThemeManager(settings.Current, () => palette == "dark", () => palette == "contrast");
        session.SaveSystemPrompt(new SystemPrompt { Name = "Кратко", Text = "Отвечай кратко." });
        settings.Current.ActiveProfile.AnswerOutput.Destination = TextDestination.CursorCard;
        var window = new SettingsWindow(session, settings, new RecordingSession(settings: settings), new GlobalShortcuts(new FreeHotkeys()));
        var page = Detach(window, session);
        try
        {
            await session.LoadApiKeyIfNeededAsync();
            window.NewName.Text = settings.Current.ActiveProfile.Name;
            window.Hotkeys.Discard(); // The list normally loads when the window appears.
            var tabs = new[] { window.ProviderTab, window.ProfilesTab, window.HotkeysTab, window.AppearanceTab };
            foreach (var tab in tabs)
            {
                tab.IsSelected = true;
                foreach (var size in new[] { Normal, Smallest })
                {
                    await Layout(page, size);
                    var name = $"settings-{tab.Name}-{(size == Normal ? "normal" : "small")}-{palette}";
                    Save(page, size, name + ".png");
                    Assert.Single(tabs.Select(t => Bounds(t, page).Left).Distinct());
                    Assert.All(tabs, t => Assert.True(Bounds(t, page).Bottom <= size.Height));
                    foreach (var scroll in Descendants<ScrollViewer>((DependencyObject)tab.Content).Where(s => s.TemplatedParent is null && s.Visibility == Visibility.Visible))
                    {
                        Assert.True(scroll.ViewportHeight > 90, $"{name}: only {scroll.ViewportHeight} left to scroll");
                        Assert.Equal(0, scroll.ScrollableWidth);
                    }
                    foreach (var button in Descendants<Button>((DependencyObject)tab.Content).Where(b => b.ActualWidth > 0))
                        Assert.True(Bounds(button, page).Right <= size.Width - 20, $"{name}: {button.Content} is cut off");
                }
                if (tab == window.ProviderTab)
                {
                    await foreach (var percent in LayoutAtCommonScales(page, Smallest))
                    {
                        var title = window.ReadinessTitle;
                        Assert.True(Bounds(title, page).Right < Bounds(window.CheckButton, page).Left);
                        Assert.True(title.ActualHeight > 1.5 * title.FontSize, $"Title didn't wrap at {percent}%");
                        Save(page, Smallest, $"settings-provider-{percent}-{palette}.png");
                    }
                }
                if (tab == window.ProfilesTab)
                {
                    // The long page: look at every part of it.
                    await Layout(page, Normal);
                    var scroll = Descendants<ScrollViewer>((DependencyObject)tab.Content).First(s => s.TemplatedParent is null);
                    window.CursorEditor.Options.IsExpanded = true;
                    for (var part = 1; part <= 4; part++)
                    {
                        scroll.ScrollToVerticalOffset(part * 440);
                        await Layout(page, Normal);
                        Save(page, Normal, $"settings-ProfilesTab-part{part}-{palette}.png");
                    }
                }
            }
            Assert.Equal(Visibility.Visible, window.DuplicateName.Visibility);
            Assert.Equal(ShortcutCommand.All.Count, window.Hotkeys.Rows.Items.Count);
            Assert.Same(window.FindResource("TextBrush"), window.CursorEditor.Options.Foreground);
        }
        finally
        {
            CaptWindow.IsQuitting = true;
            window.Close();
        }
    });

    [Fact]
    public Task ThemeChoiceKeepsSectionAndUnsavedInput() => UiThread.Run(async () =>
    {
        WindowRenderTests.EnsureAppResources();
        var (session, settings, _) = WindowRenderTests.CreateSession();
        using var themes = new ThemeManager(settings.Current, () => false, () => false);
        var window = new SettingsWindow(session, settings, new RecordingSession(settings: settings), new GlobalShortcuts(new FreeHotkeys()));
        window.ThemeChanged += themes.Refresh;
        var page = Detach(window, session);
        try
        {
            window.KeyBox.Password = "draft";
            window.NewName.Text = "Лекции";
            window.AppearanceTab.IsSelected = true;
            await Layout(page, Normal);
            var light = page.Background.ToString();
            window.DarkTheme.IsChecked = true;
            ApplyPalette(page);
            await Layout(page, Normal);
            Assert.Equal(AppTheme.Dark, settings.Current.Theme);
            Assert.NotEqual(light, page.Background.ToString());
            Assert.True(window.AppearanceTab.IsSelected);
            Assert.Equal("draft", window.KeyBox.Password);
            Assert.Equal("Лекции", window.NewName.Text);
        }
        finally
        {
            CaptWindow.IsQuitting = true;
            window.Close();
        }
    });

    [Fact]
    public Task SelectionSwitchChangesOnlyItsOwnConsent() => UiThread.Run(async () =>
    {
        WindowRenderTests.EnsureAppResources();
        var (session, settings, _) = WindowRenderTests.CreateSession();
        var window = new SettingsWindow(session, settings, new RecordingSession(settings: settings), new GlobalShortcuts(new FreeHotkeys()));
        var page = Detach(window, session);
        try
        {
            window.ProfilesTab.IsSelected = true;
            await Layout(page, Normal);
            var profile = settings.Current.ActiveProfile;
            var before = (profile.AutoSendScreenshots, profile.AfterStop, profile.ScreenshotLimit);
            Assert.False(window.AutoSelectionBox.IsChecked);
            foreach (var send in new[] { true, false })
            {
                window.AutoSelectionBox.IsChecked = send;
                window.AutoSelectionBox.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                Assert.Equal(send, profile.AutoSendSelection);
                Assert.Equal(before, (profile.AutoSendScreenshots, profile.AfterStop, profile.ScreenshotLimit));
                await Layout(page, Normal);
                var hint = Descendants<TextBlock>(page).Single(t => t.Text == session.SelectionHint);
                hint.BringIntoView();
                await Layout(page, Normal);
                Assert.Contains(send ? "сразу в" : "в буфер Capt", hint.Text);
                Save(page, Normal, $"settings-selection-{(send ? "send" : "buffer")}.png");
            }
        }
        finally
        {
            CaptWindow.IsQuitting = true;
            window.Close();
        }
    });

    [Fact]
    public Task QuestionFieldIsAlwaysAvailableAndKeepsTheAnswerLayout() => UiThread.Run(async () =>
    {
        WindowRenderTests.EnsureAppResources();
        var (session, settings, _) = WindowRenderTests.CreateSession();
        var first = settings.Current.ActiveProfile;
        first.AnswerOutput.Destination = TextDestination.Window;
        first.Question = new() { Width = 333, OffsetX = -158, OffsetY = 7 };
        var window = new SettingsWindow(session, settings, new RecordingSession(settings: settings), new GlobalShortcuts(new FreeHotkeys()));
        var page = Detach(window, session);
        try
        {
            window.ProfilesTab.IsSelected = true;
            await Layout(page, Normal);
            window.QuestionEditor.BringIntoView();
            await Layout(page, Normal);
            Assert.True(window.QuestionWidth.ActualWidth > 0);
            // Values that are not in the lists stay as they were saved.
            Assert.Equal((333, -158, 7), (window.QuestionWidth.SelectedItem, window.QuestionX.SelectedValue, window.QuestionY.SelectedValue));
            Assert.Contains("158 влево", window.QuestionX.Text);
            Assert.Contains("7 ниже", window.QuestionY.Text);
            window.QuestionWidth.SelectedItem = 480;
            window.QuestionLines.SelectedItem = 6;
            window.QuestionSize.SelectedItem = 20;
            window.QuestionX.SelectedValue = -100;
            window.QuestionY.SelectedValue = -36;
            Assert.False(window.QuestionTextBox.IsChecked);
            Assert.Equal((false, null), (first.Question.ShowText, first.Question.Opacity));
            window.QuestionTextBox.IsChecked = true;
            window.QuestionTextBox.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.QuestionOpacity.SelectedValue = 6;
            Assert.Equal((true, 6), (first.Question.ShowText, first.Question.Opacity));
            var question = first.Question;
            Assert.Equal((480, 6, 20, -100, -36), (question.Width, question.Lines, question.FontSize, question.OffsetX, question.OffsetY));
            var answer = first.AnswerOutput;
            Assert.Equal((316, 4, 28, 36, null), (answer.CursorWidth, answer.CursorLines, answer.CursorOffsetX, answer.CursorOffsetY, answer.CursorFontSize));
            await Layout(page, Normal);
            Save(page, Normal, "settings-question-field.png");

            window.NewName.Text = "Лекции";
            window.AddProfile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal((316, 28, -10), (window.QuestionWidth.SelectedItem, window.QuestionX.SelectedValue, window.QuestionY.SelectedValue));
            Assert.Equal((false, 0), (window.QuestionTextBox.IsChecked, window.QuestionOpacity.SelectedValue));
            window.Profiles.SelectedItem = first;
            Assert.Equal((480, -100, -36), (window.QuestionWidth.SelectedItem, window.QuestionX.SelectedValue, window.QuestionY.SelectedValue));
            Assert.Equal((true, 6), (window.QuestionTextBox.IsChecked, window.QuestionOpacity.SelectedValue));
            Assert.Same(question, first.Question);
        }
        finally
        {
            CaptWindow.IsQuitting = true;
            window.Close();
        }
    });

    private sealed class FreeHotkeys : IHotkeyPlatform
    {
        public bool Register(int id, Hotkey key) => true;
        public void Unregister(int id) { }
        public bool AreModifiersDown(HotkeyModifiers modifiers) => false;
    }
}
