using System.Text.Json;
using Capt.Core;

namespace Capt.Core.Tests;

public sealed class StealthProfileTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("capt-profiles-");
    private string SettingsPath => Path.Combine(_folder.FullName, "settings.json");
    public void Dispose() => _folder.Delete(true);

    [Fact]
    public void OldTextOptInSurvivesWithoutEnablingScreenshots()
    {
        var id = Guid.NewGuid();
        File.WriteAllText(SettingsPath, $$"""
            {"ActiveProfileId":"{{id}}","Profiles":[{"Id":"{{id}}","AfterStop":1,
              "TranscriptProvider":0,"TemplateId":"lecture"}]}
            """);
        var store = new JsonSettingsStore(SettingsPath);
        var profile = store.Current.ActiveProfile;
        Assert.Equal(AfterStopAction.SaveAndAnalyze, profile.AfterStop);
        Assert.False(profile.AutoSendScreenshots);
        Assert.Equal(5, profile.ScreenshotLimit);
        store.Update(s =>
        {
            s.ActiveProfile.AutoSendScreenshots = true;
            s.ActiveProfile.ScreenshotLimit = 12;
        });
        var restored = new JsonSettingsStore(SettingsPath).Current;
        Assert.True(restored.ActiveProfile.AutoSendScreenshots);
        Assert.Equal(12, restored.ActiveProfile.ScreenshotLimit);
        Assert.Equal(AfterStopAction.SaveAndAnalyze, restored.ActiveProfile.AfterStop);
        var fresh = restored.AddProfile("Новый");
        Assert.False(fresh.AutoSendScreenshots);
        Assert.Equal(AfterStopAction.SaveOnly, fresh.AfterStop);
        fresh.ScreenshotLimit = int.MaxValue;
        Assert.Equal(5, fresh.ScreenshotLimit);
    }

    [Fact]
    public void LegacySettingsMigrateOnceWithoutEnablingTranscriptUpload()
    {
        const string legacy = """
            {
              "StealthMode": true, "EnableCaptureProtection": false,
              "OpenRouterModel": "custom", "GeminiModel": "vision", "TranscriptTemplateId": "lecture",
              "SystemPrompts": {
                "ActiveId": "163bed07-d4ac-4959-9476-6b880cd439b1",
                "Prompts": [{"Id": "163bed07-d4ac-4959-9476-6b880cd439b1", "Name":"Код", "Text":"Поясни"}]
              },
              "WindowPlacements": {"CaptWorkspace": [1,2,900,700]},
              "StatusItemWidth": 80, "StatusItemScrollSpeed": 54, "StatusItemOpacityStep": 6,
              "StealthAnswerHideFullScreen": true, "StealthAnswerCorner": "TopLeft",
              "StealthAnswerAppPositions": {"Player.exe": [3,4]}, "StealthAnswerTextOpacity": 7
            }
            """;
        File.WriteAllText(SettingsPath, legacy);
        var store = new JsonSettingsStore(SettingsPath);
        Assert.Equal(legacy, File.ReadAllText(SettingsPath));
        var id = store.Current.ActiveProfile.Id;
        store.Update(s => s.AnswerOutput.StatusItemWidth = 100);
        using var saved = JsonDocument.Parse(File.ReadAllText(SettingsPath));
        Assert.False(saved.RootElement.TryGetProperty("StatusItemWidth", out _));
        var settings = new JsonSettingsStore(SettingsPath).Current;
        var profile = Assert.Single(settings.Profiles);
        Assert.Equal(id, profile.Id);
        Assert.True(settings.StealthMode);
        Assert.False(settings.EnableCaptureProtection);
        Assert.Equal("custom", settings.OpenRouterModel);
        Assert.Equal("vision", settings.GeminiModel);
        Assert.Equal("lecture", settings.TranscriptTemplateId);
        Assert.Equal("lecture", profile.TemplateId);
        Assert.Equal(ApiProvider.OpenRouter, profile.TranscriptProvider);
        Assert.Equal(AfterStopAction.SaveOnly, profile.AfterStop);
        Assert.Equal(TextDestination.Hidden, profile.TranscriptOutput.Destination);
        Assert.Equal("Поясни", settings.SystemPrompts.Prompts.Single(p => p.Id == settings.SystemPrompts.ActiveId).Text);
        Assert.Equal([1d, 2, 900, 700], settings.WindowPlacements["CaptWorkspace"]);
        Assert.Equal(100, settings.AnswerOutput.StatusItemWidth);
        Assert.Equal(54, settings.AnswerOutput.StatusItemScrollSpeed);
        Assert.Equal(6, settings.AnswerOutput.StatusItemOpacityStep);
        Assert.True(settings.AnswerOutput.HideFullScreen);
        Assert.Equal(AnswerCorner.TopLeft, AnswerPlacement.GlobalCorner(settings));
        Assert.Equal(new AnswerPosition(3, 4), AnswerPlacement.PositionFor(settings, "player.EXE"));
        Assert.Equal(7, settings.AnswerOutput.TextOpacity);
    }

    [Fact]
    public void ActiveProfileAndIndependentOutputsSurviveRestart()
    {
        var store = new JsonSettingsStore(SettingsPath);
        var first = store.Current.ActiveProfile;
        store.Update(s =>
        {
            s.ReviewProfileOnEntry = true;
            first.AnswerOutput.StatusItemWidth = 110;
            var profile = s.AddProfile("Лекции");
            profile.ProcessName = "Player";
            profile.Language = "en";
            profile.AfterStop = AfterStopAction.SaveAndAnalyze;
            profile.TranscriptProvider = ApiProvider.OpenRouter;
            profile.TemplateId = "lecture";
            profile.TranscriptOutput.Destination = TextDestination.Overlay;
            profile.TranscriptOutput.TextOpacity = 4;
            profile.TranscriptOutput.FontSize = 17;
            profile.TranscriptOutput.Tint = TextTint.Sky;
            profile.AnswerOutput.Tint = TextTint.Rose;
            profile.AnswerOutput.Destination = TextDestination.Window;
        });
        AnswerPlacement.Nudge(store, "Slides", ShortcutDirection.Left);
        var settings = new JsonSettingsStore(SettingsPath).Current;
        Assert.Equal(2, settings.Profiles.Count);
        Assert.True(settings.ReviewProfileOnEntry);
        var active = settings.ActiveProfile;
        Assert.Equal("Лекции", active.Name);
        Assert.Equal("Player", active.ProcessName);
        Assert.Equal("en", active.Language);
        Assert.Equal(AfterStopAction.SaveAndAnalyze, active.AfterStop);
        Assert.Equal(ApiProvider.OpenRouter, active.TranscriptProvider);
        Assert.Equal(ApiProvider.Gemini, settings.Provider);
        Assert.Equal("lecture", active.TemplateId);
        Assert.Equal(TextDestination.Overlay, active.TranscriptOutput.Destination);
        Assert.Equal(4, active.TranscriptOutput.TextOpacity);
        Assert.Equal(17, active.TranscriptOutput.Size(13));
        Assert.Equal(TextTint.Sky, active.TranscriptOutput.Tint);
        Assert.Equal(TextTint.Rose, active.AnswerOutput.Tint);
        Assert.Equal(13, active.AnswerOutput.Size(13));
        Assert.Equal(TextDestination.Window, active.AnswerOutput.Destination);
        Assert.Null(active.AnswerOutput.TextOpacity);
        Assert.Null(active.AnswerOutput.StatusItemWidth);
        Assert.True(active.AnswerOutput.AppPositions.ContainsKey("slides"));
        settings.ActiveProfileId = first.Id;
        Assert.Empty(settings.AnswerOutput.AppPositions);
        Assert.Equal(110, settings.AnswerOutput.StatusItemWidth);
        Assert.Equal(AfterStopAction.SaveOnly, settings.ActiveProfile.AfterStop);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""[null,{"AfterStop":1,"Language":"bad","TranscriptOutput":null,"AnswerOutput":null}]""")]
    [InlineData("""[{"AfterStop":1,"TranscriptProvider":0,"TemplateId":"brief"}]""")]
    public void MissingOrBrokenProfileSelectionFallsBackToLocalRecording(string profiles)
    {
        File.WriteAllText(SettingsPath, $$"""{"Provider":1,"Profiles":{{profiles}}}""");
        var settings = new JsonSettingsStore(SettingsPath).Current;
        Assert.Equal(ApiProvider.Gemini, settings.Provider);
        Assert.Equal(AfterStopAction.SaveOnly, settings.ActiveProfile.AfterStop);
        Assert.Equal("ru", settings.ActiveProfile.Language);
        Assert.Equal(TextDestination.Hidden, settings.ActiveProfile.TranscriptOutput.Destination);
        Assert.Equal(TextDestination.Overlay, settings.AnswerOutput.Destination);
    }

    [Fact]
    public void CursorTextInheritsOldStyleAndSavesChangesSeparately()
    {
        File.WriteAllText(SettingsPath, """
            {"Profiles":[{"AnswerOutput":{"Destination":4,"FontSize":16,"TextOpacity":6,"Tint":2}}]}
            """);
        var store = new JsonSettingsStore(SettingsPath);
        var original = store.Current.AnswerOutput;
        Assert.Equal(16, original.Size(13));
        Assert.Equal(0.6, original.Alpha());
        Assert.Equal(TextTint.Mint, original.Color());
        Assert.Equal(4, original.CursorLines);
        store.Update(s =>
        {
            original.CursorFontSize = 26;
            original.CursorTint = TextTint.Black;
            original.SetOpacity(4);
            original.CursorLines = 6;
            original.CursorWidth = 480;
            original.CursorOffsetX = 0;
            original.CursorOffsetY = 16;
            original.CursorPageSeconds = 7;
            original.CursorShadow = false;
            s.AddProfile("other");
        });

        var profiles = new JsonSettingsStore(SettingsPath).Current.Profiles;
        var loaded = profiles[0].AnswerOutput;
        Assert.Equal((26, TextTint.Black, 0.4), (loaded.Size(13), loaded.Color(), loaded.Alpha()));
        Assert.Equal((6, 480, 0, 16, 7), (loaded.CursorLines, loaded.CursorWidth, loaded.CursorOffsetX,
            loaded.CursorOffsetY, loaded.CursorPageSeconds));
        Assert.False(loaded.CursorShadow);
        loaded.Destination = TextDestination.Overlay;
        Assert.Equal((16, TextTint.Mint, 0.6), (loaded.Size(13), loaded.Color(), loaded.Alpha()));
        Assert.Equal(4, profiles[1].AnswerOutput.CursorLines);
        Assert.True(profiles[1].AnswerOutput.CursorShadow);
    }

    [Fact]
    public void QuestionTakesTheOldLayoutOnceAndThenKeepsItsOwn()
    {
        File.WriteAllText(SettingsPath, """
            {"Profiles":[{"AnswerOutput":{"Destination":2,"FontSize":16,"CursorWidth":480,"CursorLines":6,"CursorOffsetX":12}},
              {"AnswerOutput":{"FontSize":16,"CursorFontSize":24}}]}
            """);
        var store = new JsonSettingsStore(SettingsPath);
        static (int, int, int, int, int) Layout(StealthProfile profile) => (profile.Question.Width, profile.Question.Lines,
            profile.Question.FontSize, profile.Question.OffsetX, profile.Question.OffsetY);
        Assert.Equal((480, 6, 16, 12, -10), Layout(store.Current.Profiles[0]));
        Assert.Equal((316, 4, 24, 28, -10), Layout(store.Current.Profiles[1]));
        store.Update(s =>
        {
            var output = s.Profiles[0].AnswerOutput;
            (output.CursorWidth, output.CursorLines, output.CursorFontSize, output.CursorOffsetX) = (200, 1, 28, 100);
            (s.Profiles[1].Question.OffsetX, s.Profiles[1].Question.OffsetY) = (-150, 40);
            s.AddProfile("Новый");
        });
        var profiles = new JsonSettingsStore(SettingsPath).Current.Profiles;
        Assert.Equal((480, 6, 16, 12, -10), Layout(profiles[0]));
        Assert.Equal((316, 4, 24, -150, 40), Layout(profiles[1]));
        Assert.Equal((316, 4, 13, 28, -10), Layout(profiles[2]));
    }

    [Theory]
    [InlineData("null", 316, 4, 13, 28, -10)]
    [InlineData("""{"Width":-9,"Lines":0,"FontSize":800,"OffsetX":-100000,"OffsetY":100000}""", 180, 1, 13, -640, 400)]
    public void BrokenQuestionLayoutStaysUsable(string question, int width, int lines, int size, int x, int y)
    {
        File.WriteAllText(SettingsPath, $$"""{"Profiles":[{"Question":{{question}}}]}""");
        var loaded = new JsonSettingsStore(SettingsPath).Current.ActiveProfile.Question;
        Assert.Equal((width, lines, size, x, y), (loaded.Width, loaded.Lines, loaded.FontSize, loaded.OffsetX, loaded.OffsetY));
    }

    [Fact]
    public void QuestionTextIsHiddenUntilTheUserShowsIt()
    {
        File.WriteAllText(SettingsPath, """{"Profiles":[{"Question":{"Width":480}},{"Question":{"Opacity":1}},{"Question":{"Opacity":11}}]}""");
        var store = new JsonSettingsStore(SettingsPath);
        Assert.All(store.Current.Profiles, profile => Assert.Equal((false, null), (profile.Question.ShowText, profile.Question.Opacity)));
        // The field follows the answer until it gets its own opacity, but never becomes paler than half.
        var answer = new TextOutputSettings { TextOpacity = 1 };
        Assert.Equal(5, new QuestionSettings().OpacityStep(answer));
        answer.TextOpacity = 8;
        Assert.Equal(8, new QuestionSettings().OpacityStep(answer));
        Assert.Equal(6, new QuestionSettings { Opacity = 6 }.OpacityStep(answer));
        store.Update(s => (s.Profiles[0].Question.ShowText, s.Profiles[0].Question.Opacity) = (true, 7));
        var question = new JsonSettingsStore(SettingsPath).Current.Profiles[0].Question;
        Assert.Equal((true, 7, 480), (question.ShowText, question.Opacity, question.Width));
    }

    [Fact]
    public void InvalidCursorLayoutCannotBreakPaginationOrScrolling()
    {
        File.WriteAllText(SettingsPath, """
            {"Profiles":[{"AnswerOutput":{"Destination":4,"CursorFontSize":800,"CursorTint":325,
              "CursorOpacity":-5,"CursorLines":0,"CursorPageSeconds":-10,"CursorWidth":-9,
              "CursorOffsetX":100000,"CursorOffsetY":-1}}]}
            """);
        var output = new JsonSettingsStore(SettingsPath).Current.AnswerOutput;
        Assert.Equal((13, TextTint.Automatic, 1d), (output.Size(13), output.Color(), output.Alpha()));
        Assert.Equal((1, 1, 180, 120, 0), (output.CursorLines, output.CursorPageSeconds, output.CursorWidth,
            output.CursorOffsetX, output.CursorOffsetY));
    }

    [Fact]
    public void TaskbarSettingsMigrateAndCursorPreferencesStayWithProfile()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                { "Profiles": [ { "AnswerOutput": { "Destination": 3, "StatusItemOpacityStep": 6 },
                    "TranscriptOutput": { "Destination": 3 }, "Cursor": { "Size": 900, "OffsetX": -700 } } ] }
                """);
            var store = new JsonSettingsStore(path);
            var first = store.Current.ActiveProfile;
            Assert.Equal(TextDestination.Overlay, first.AnswerOutput.Destination);
            Assert.Equal(0.6, first.AnswerOutput.Alpha());
            Assert.Equal(TextDestination.Overlay, first.TranscriptOutput.Destination);
            Assert.Equal(AnswerVisibility.Manual, first.ShowAnswers);
            Assert.False(first.CopyAnswers);
            Assert.Equal(20, first.Cursor.Size);
            Assert.Equal(-60, first.Cursor.OffsetX);
            store.Update(s =>
            {
                first.CopyAnswers = true;
                first.AnswerOutput.Destination = TextDestination.CursorCard;
                first.Cursor.Ready = SignalColor.Mint;
                first.Cursor.Enabled = false;
                s.AddProfile("Второй");
            });
            var profiles = new JsonSettingsStore(path).Current.Profiles;
            Assert.True(profiles[0].CopyAnswers);
            Assert.False(profiles[0].Cursor.Enabled);
            Assert.Equal(SignalColor.Mint, profiles[0].Cursor.Ready);
            Assert.Equal(TextDestination.CursorCard, profiles[0].AnswerOutput.Destination);
            Assert.True(profiles[1].Cursor.Enabled);
            Assert.False(profiles[1].CopyAnswers);
            Assert.Equal(TextDestination.Overlay, profiles[1].AnswerOutput.Destination);
        }
        finally { File.Delete(path); }
    }
}
