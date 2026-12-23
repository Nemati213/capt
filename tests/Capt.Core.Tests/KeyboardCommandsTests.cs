using System.Text.Json;
using Capt.Core;

namespace Capt.Core.Tests;

/// <summary>Stage 10.3–10.4: buffer, request and quick-pick commands share one catalog in both modes.</summary>
public sealed class KeyboardCommandsTests
{
    private static RecordingEntry Entry(string time) =>
        RecordingEntry.FromCapt(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), $"2026-12-20_{time}_000_123.wav"));

    [Fact]
    public void DefaultCatalogIsConflictFreeAndStoresNewCommandsByName()
    {
        var map = new ShortcutMap();
        foreach (var command in ShortcutCommand.All) Assert.Null(map.Problem(command));
        Assert.Equal("Ctrl+Alt+Backspace", map.Label(CaptAction.RemoveLastAttachment));
        Assert.Equal("Ctrl+Alt+Shift+Backspace", map.Label(CaptAction.ClearBuffer));
        Assert.Equal("Ctrl+Alt+Q", map.Label(CaptAction.CancelRequest));
        Assert.Equal("Ctrl+Alt+Shift+G", map.Label(CaptAction.RetryRequest));
        Assert.Equal("Ctrl+Alt+C", map.Label(CaptAction.CopyAnswer));
        Assert.Equal("Ctrl+Alt+F", map.Label(CaptAction.PickProfile));
        Assert.Equal("Ctrl+Alt+Shift+B", map.Label(CaptAction.PickSource));
        Assert.Equal("Ctrl+Alt+Y", map.Label(CaptAction.PickInstruction));
        Assert.Equal("Ctrl+Alt+N", map.Label(CaptAction.ToggleLiveTranscript));

        map[ShortcutCommand.For(CaptAction.CopyAnswer)] = new(ShortcutKey.F7);
        var json = JsonSerializer.Serialize(map);
        Assert.Contains("\"CopyAnswer\":", json);
        var restored = JsonSerializer.Deserialize<ShortcutMap>(json)!;
        Assert.Equal("Ctrl+Alt+F7", restored.Label(CaptAction.CopyAnswer));
        Assert.Equal("Ctrl+Alt+Q", restored.Label(CaptAction.CancelRequest));
    }

    [Fact]
    public void LiveTranscriptSharesKeysOnlyWithCommandsOfTheOtherMode()
    {
        var live = ShortcutCommand.For(CaptAction.ToggleLiveTranscript);
        Assert.True(live.StealthOnly);
        var map = new ShortcutMap { [live] = new(ShortcutKey.O) };
        Assert.Null(map.Problem(live)); // Ctrl+Alt+O shows the window in normal mode only.
        map[live] = new(ShortcutKey.M);
        Assert.Null(map.Problem(live));
        var copy = ShortcutCommand.For(CaptAction.CopyAnswer);
        map = new ShortcutMap { [copy] = new(ShortcutKey.O) };
        Assert.Contains("Показать окно Capt", map.Problem(copy));
        map = new ShortcutMap { [copy] = new(ShortcutKey.M) };
        Assert.Contains("Бегущая строка", map.Problem(copy)); // Normal mode starts the ticker with Ctrl+Alt+M.
    }

    [Fact]
    public void OlderSettingsKeepTheirKeysWhenANewDefaultCollides()
    {
        var restored = JsonSerializer.Deserialize<ShortcutMap>(
            """{"Enabled":true,"Settings":"Ctrl+Alt+F","SendTranscript":"Ctrl+Alt+Shift+B"}""")!;
        Assert.Equal("Ctrl+Alt+F", restored.Label(CaptAction.Settings));
        Assert.Equal("Ctrl+Alt+Shift+B", restored.Label(CaptAction.SendTranscript));
        Assert.Null(restored.Label(CaptAction.PickProfile));
        Assert.Null(restored.Label(CaptAction.PickSource));
        Assert.Equal("Ctrl+Alt+Y", restored.Label(CaptAction.PickInstruction));
        Assert.Contains("\"PickProfile\":null", JsonSerializer.Serialize(restored));
        Assert.Contains($"\"Layout\":{ShortcutCommand.Layout}", JsonSerializer.Serialize(restored));
        // Commands the saved layout already knew never give up their defaults: a conflict resets everything.
        var broken = JsonSerializer.Deserialize<ShortcutMap>("""{"Settings":"Ctrl+Alt+G"}""")!;
        Assert.Equal("Ctrl+Alt+,", broken.Label(CaptAction.Settings));
        Assert.Equal("Ctrl+Alt+G", broken.Label(CaptAction.SendTranscript));
        var current = JsonSerializer.Deserialize<ShortcutMap>("""{"Layout":2,"Settings":"Ctrl+Alt+F"}""")!;
        Assert.Equal("Ctrl+Alt+,", current.Label(CaptAction.Settings));
        Assert.Equal("Ctrl+Alt+F", current.Label(CaptAction.PickProfile));
    }

    [Fact]
    public void StealthSwitchGivesItsKeyUpToAStealthCommandSavedByAnOlderLayout()
    {
        var toggle = ShortcutCommand.For(CaptAction.ToggleStealth);
        Assert.False(toggle.NormalOnly);
        Assert.False(toggle.StealthOnly);

        // Layout 5 released Ctrl+Alt+T in Stealth Mode, so this assignment was valid there.
        var restored = JsonSerializer.Deserialize<ShortcutMap>(
            """{"Layout":5,"PickOutput":"Ctrl+Alt+T","CopyAnswer":"Ctrl+Alt+F7"}""")!;
        Assert.Equal("Ctrl+Alt+T", restored.Label(CaptAction.PickOutput));
        Assert.Equal("Ctrl+Alt+F7", restored.Label(CaptAction.CopyAnswer));
        Assert.Null(restored.Label(CaptAction.ToggleStealth));
        var reopened = JsonSerializer.Deserialize<ShortcutMap>(JsonSerializer.Serialize(restored))!;
        Assert.Equal("Ctrl+Alt+T", reopened.Label(CaptAction.PickOutput));
        Assert.Null(reopened.Label(CaptAction.ToggleStealth));

        // The switch moved onto the default key of a Stealth Mode command.
        var moved = JsonSerializer.Deserialize<ShortcutMap>("""{"Layout":5,"ToggleStealth":"Ctrl+Alt+P"}""")!;
        Assert.Equal("Ctrl+Alt+P", moved[ShortcutCommand.For(StealthKey.Pin)]?.ToString());
        Assert.Null(moved.Label(CaptAction.ToggleStealth));

        var untouched = JsonSerializer.Deserialize<ShortcutMap>("""{"Layout":5,"ToggleStealth":"Ctrl+Alt+F8"}""")!;
        Assert.Equal("Ctrl+Alt+F8", untouched.Label(CaptAction.ToggleStealth));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoveLastTakesTheNewestAttachmentAcrossScreenshotsAndTexts(bool stealth)
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = stealth;
        var session = rig.Create();
        var entry = Entry("09-00-00");
        await session.CaptureAsync(false);
        var first = session.Screenshot!;
        var older = new BufferedTranscript(entry, "первый текст", false);
        session.BufferTranscript(older);
        await session.CaptureAsync(true);
        var second = session.Screenshot!;
        var newer = new BufferedTranscript(entry, "второй текст", false);
        session.BufferTranscript(newer);

        Assert.True(CaptAction.RemoveLastAttachment.IsEnabled(session));
        Assert.Same(newer, session.LastAttachment);
        Assert.True(session.DiscardLast());
        Assert.Same(older, Assert.Single(session.Buffer.Transcripts));
        Assert.True(session.DiscardLast());
        Assert.Same(first, Assert.Single(session.Buffer.Screenshots));
        Assert.Same(first, session.Screenshot);
        Assert.True(session.DiscardLast());
        Assert.Empty(session.Buffer.Transcripts);
        Assert.True(session.DiscardLast());
        Assert.False(session.DiscardLast());
        Assert.Null(session.LastAttachment);
        Assert.False(CaptAction.RemoveLastAttachment.IsEnabled(session));
        Assert.Empty(rig.Client.Calls);
        Assert.Empty(rig.Client.Batches);
        _ = second;
    }

    [Fact]
    public async Task RemoveLastSkipsAScreenshotThatIsBeingSent()
    {
        var rig = new Harness();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        var kept = session.Screenshot!;
        await session.CaptureAsync(false);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Client.RespondImage = _ => reply.Task;
        var send = session.SendAsync();
        Assert.Same(kept, session.LastAttachment);
        session.DiscardLast();
        Assert.DoesNotContain(kept, session.Buffer.Screenshots);
        Assert.Null(session.LastAttachment);
        reply.SetResult("готово");
        await send;
        Assert.Single(rig.Client.Calls);
    }

    [Fact]
    public async Task AttachmentsReturnedByAFailedRequestAreOlderThanNewOnes()
    {
        var rig = new Harness();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        await session.CaptureAsync(false);
        var old = session.Buffer.Screenshots.ToArray();
        rig.Client.Respond = () => throw new ProviderException("Сервис недоступен");
        await session.FlushAsync(session.ManualTarget, () => { });
        Assert.True(CaptAction.RetryRequest.IsEnabled(session));
        await session.CaptureAsync(false);
        var fresh = session.Screenshot!;
        await session.SelectProviderAsync(ApiProvider.Gemini);
        Assert.Equal([old[0], old[1], fresh], session.Buffer.Screenshots);
        Assert.Same(fresh, session.LastAttachment);
        session.DiscardLast();
        Assert.Same(old[1], session.LastAttachment);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearBufferIsAvailableOnlyForUnassignedAttachments(bool stealth)
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = stealth;
        var session = rig.Create();
        Assert.False(CaptAction.ClearBuffer.IsEnabled(session));
        await session.CaptureAsync(false);
        session.BufferTranscript(new BufferedTranscript(Entry("09-10-00"), "текст", false));
        Assert.True(session.CanClearBuffer);
        Assert.True(CaptAction.ClearBuffer.IsEnabled(session));
        session.ClearBuffer();
        Assert.Empty(session.Buffer.Screenshots);
        Assert.Empty(session.Buffer.Transcripts);
        Assert.False(CaptAction.ClearBuffer.IsEnabled(session));
        Assert.Empty(rig.Client.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestCommandsFollowTheQueue(bool stealth)
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = stealth;
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        Assert.False(CaptAction.CancelRequest.IsEnabled(session));
        Assert.False(CaptAction.RetryRequest.IsEnabled(session));
        Assert.False(CaptAction.CopyAnswer.IsEnabled(session));
        Assert.Equal(stealth, CaptAction.ToggleLiveTranscript.IsEnabled(session));
        Assert.True(CaptAction.PickInstruction.IsEnabled(session));

        await session.CaptureAsync(false);
        rig.Client.RespondImage = ct => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => "поздно", TaskScheduler.Default);
        var send = session.FlushAsync(session.ManualTarget, () => { });
        Assert.True(CaptAction.CancelRequest.IsEnabled(session));
        Assert.Equal(stealth, CaptAction.PickInstruction.IsEnabled(session)); // Normal mode waits for the request.
        session.CancelAnalysis();
        await send;
        Assert.False(CaptAction.CancelRequest.IsEnabled(session));
        Assert.True(CaptAction.RetryRequest.IsEnabled(session));

        rig.Client.RespondImage = null;
        await session.RetryAnalysisAsync();
        Assert.Equal(2, rig.Client.Calls.Count);
        Assert.False(CaptAction.RetryRequest.IsEnabled(session));
        Assert.True(CaptAction.CopyAnswer.IsEnabled(session));
    }

    [Fact]
    public void ReadingCommandsShareKeysAcrossModesWithoutConflicts()
    {
        var map = new ShortcutMap();
        Assert.Equal("Ctrl+Alt+Shift+A", map.Label(CaptAction.ToggleAnswer));
        Assert.Equal("Ctrl+Alt+PageUp", map.Label(CaptAction.PreviousAnswer));
        Assert.Equal("Ctrl+Alt+PageDown", map.Label(CaptAction.NextAnswer));
        Assert.Equal("Ctrl+Alt+Shift+O", map.Label(CaptAction.PickOutput));
        Assert.Equal("Ctrl+Alt+M", map.Label(CaptAction.ToggleTicker));
        Assert.Equal("Ctrl+Alt+9", map.Label(CaptAction.SlowerTicker));
        Assert.Equal("Ctrl+Alt+0", map.Label(CaptAction.FasterTicker));
        foreach (var action in new[] { CaptAction.ToggleTicker, CaptAction.SlowerTicker, CaptAction.FasterTicker })
            Assert.True(ShortcutCommand.For(action).NormalOnly);
        foreach (var action in new[] { CaptAction.PreviousAnswer, CaptAction.NextAnswer, CaptAction.PickOutput })
            Assert.True(ShortcutCommand.For(action).StealthOnly);
        Assert.False(ShortcutCommand.For(CaptAction.ToggleAnswer).StealthOnly);
        Assert.False(ShortcutCommand.For(CaptAction.ToggleAnswer).NormalOnly);

        var layout2 = JsonSerializer.Deserialize<ShortcutMap>("""{"Layout":2,"CopyAnswer":"Ctrl+Alt+PageUp"}""")!;
        Assert.Equal("Ctrl+Alt+PageUp", layout2.Label(CaptAction.CopyAnswer));
        Assert.Null(layout2.Label(CaptAction.PreviousAnswer));
        Assert.Equal("Ctrl+Alt+PageDown", layout2.Label(CaptAction.NextAnswer));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnavailableReasonsExplainWhatToDoWithoutPrivateText(bool stealth)
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = stealth;
        rig.Client.Respond = () => "секретный ответ";
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        foreach (var action in CaptActions.All)
        {
            var reason = action.UnavailableReason(session);
            Assert.False(string.IsNullOrWhiteSpace(reason), action.ToString());
            Assert.EndsWith(".", reason);
        }
        Assert.Equal("Нет активного запроса к ИИ.", CaptAction.CancelRequest.UnavailableReason(session));
        Assert.Equal("Ответа пока нет.", CaptAction.CopyAnswer.UnavailableReason(session));
        Assert.Contains("Нет неудачного", CaptAction.RetryRequest.UnavailableReason(session));
        Assert.Contains(stealth ? "Недоступно в Stealth Mode" : "Работает в Stealth Mode",
            (stealth ? CaptAction.ToggleTicker : CaptAction.PreviousAnswer).UnavailableReason(session));

        rig.Settings.Current.ActiveProfile.ScreenshotLimit = 1;
        session.RefreshBufferProfile();
        await session.CaptureAsync(false);
        Assert.Contains("Лимит снимков", CaptAction.CaptureScreen.UnavailableReason(session));
        await session.SendAsync();
        Assert.Equal("секретный ответ", session.Answer);
        foreach (var action in CaptActions.All)
            Assert.DoesNotContain("секретный", action.UnavailableReason(session));
    }

    [Fact]
    public void CommandFeedbackDefaultsToNotificationsAndRepairsUnknownValues()
    {
        Assert.Equal(CommandFeedback.Notification, new AppSettings().CommandFeedback);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            File.WriteAllText(path, """{"CommandFeedback":7}""");
            Assert.Equal(CommandFeedback.Notification, new JsonSettingsStore(path).Current.CommandFeedback);
            File.WriteAllText(path, """{"CommandFeedback":3}""");
            var store = new JsonSettingsStore(path);
            Assert.Equal(CommandFeedback.Off, store.Current.CommandFeedback);
            store.Update(settings => settings.CommandFeedback = CommandFeedback.Taskbar);
            Assert.Equal(CommandFeedback.Notification, new JsonSettingsStore(path).Current.CommandFeedback);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    /// <summary>Stage 10.8: a settings file written by 1.0.9 or 10.2 loads, keeps its keys and survives a restart.</summary>
    [Fact]
    public void SettingsFromEarlierVersionsKeepTheirKeysAcrossRestarts()
    {
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var path = Path.Combine(folder, "settings.json");
        Directory.CreateDirectory(folder);
        try
        {
            var profile = Guid.NewGuid();
            File.WriteAllText(path, $$"""
                {
                  "StealthMode": true,
                  "Shortcuts": { "Enabled": true, "SendTranscript": "Ctrl+Alt+F", "CaptureRegion": "Ctrl+Alt+Shift+G",
                                 "MenuAnswer": "Ctrl+Alt+PageUp", "Quit": null },
                  "Profiles": [ { "Id": "{{profile}}", "Name": "Лекции", "ProcessName": "chrome" } ],
                  "ActiveProfileId": "{{profile}}"
                }
                """);
            var store = new JsonSettingsStore(path);
            var map = store.Current.Shortcuts;
            Assert.Equal("Ctrl+Alt+F", map.Label(CaptAction.SendTranscript));
            Assert.Equal("Ctrl+Alt+Shift+G", map.Label(CaptAction.CaptureRegion));
            Assert.DoesNotContain(ShortcutCommand.All, command => command.Id == "MenuAnswer");
            Assert.Null(map.Label(CaptAction.Quit));
            // New commands whose defaults the user already took stay unassigned; the rest get their defaults.
            Assert.Null(map.Label(CaptAction.PickProfile));
            Assert.Null(map.Label(CaptAction.RetryRequest));
            Assert.Equal("Ctrl+Alt+PageUp", map.Label(CaptAction.PreviousAnswer));
            Assert.Equal("Ctrl+Alt+PageDown", map.Label(CaptAction.NextAnswer));
            Assert.Equal("Ctrl+Alt+Q", map.Label(CaptAction.CancelRequest));
            foreach (var command in ShortcutCommand.All) Assert.Null(map.Problem(command));
            Assert.Equal(CommandFeedback.Notification, store.Current.CommandFeedback);
            Assert.Equal("Лекции", store.Current.ActiveProfile.Name);

            store.Update(settings => settings.CommandFeedback = CommandFeedback.ErrorsOnly);
            var restarted = new JsonSettingsStore(path).Current;
            Assert.Equal(CommandFeedback.ErrorsOnly, restarted.CommandFeedback);
            Assert.Contains($"\"Layout\": {ShortcutCommand.Layout}", File.ReadAllText(path));
            foreach (var command in ShortcutCommand.All)
                Assert.Equal(map[command], restarted.Shortcuts[command]);
            Assert.Equal(profile, restarted.ActiveProfileId);
        }
        finally { Directory.Delete(folder, true); }
    }
}
