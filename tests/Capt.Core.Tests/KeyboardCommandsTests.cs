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
        Assert.Contains("бегущей строки", map.Problem(live));
        var copy = ShortcutCommand.For(CaptAction.CopyAnswer);
        map = new ShortcutMap { [copy] = new(ShortcutKey.O) };
        Assert.Contains("Показать окно Capt", map.Problem(copy));
        map = new ShortcutMap { [copy] = new(ShortcutKey.M) };
        Assert.Contains("бегущей строки", map.Problem(copy));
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
        Assert.Contains("\"Layout\":2", JsonSerializer.Serialize(restored));
        // Commands the saved layout already knew never give up their defaults: a conflict resets everything.
        var broken = JsonSerializer.Deserialize<ShortcutMap>("""{"Settings":"Ctrl+Alt+G"}""")!;
        Assert.Equal("Ctrl+Alt+,", broken.Label(CaptAction.Settings));
        Assert.Equal("Ctrl+Alt+G", broken.Label(CaptAction.SendTranscript));
        var current = JsonSerializer.Deserialize<ShortcutMap>("""{"Layout":2,"Settings":"Ctrl+Alt+F"}""")!;
        Assert.Equal("Ctrl+Alt+,", current.Label(CaptAction.Settings));
        Assert.Equal("Ctrl+Alt+F", current.Label(CaptAction.PickProfile));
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
}
