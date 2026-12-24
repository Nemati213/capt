using System.Text.Json;
using Capt.Core;

namespace Capt.Core.Tests;

public sealed class SelectedTextTests
{
    private static Task? Take(CaptureSession session, string text)
    {
        Assert.True(session.TakeSelection(session.RequestSelection(), text, () => { }, out var request));
        return request;
    }

    [Fact]
    public void ShortcutAppearsOnUpgradeUnlessTheUserTookIt()
    {
        Assert.Equal("Ctrl+Alt+Shift+I", new ShortcutMap().Label(CaptAction.TakeSelectedText));
        Assert.Equal("Ctrl+Alt+Shift+I",
            JsonSerializer.Deserialize<ShortcutMap>("""{"Layout":6}""")!.Label(CaptAction.TakeSelectedText));
        var taken = JsonSerializer.Deserialize<ShortcutMap>("""{"Layout":6,"Settings":"Ctrl+Alt+Shift+I"}""")!;
        Assert.Equal("Ctrl+Alt+Shift+I", taken.Label(CaptAction.Settings));
        Assert.Null(taken.Label(CaptAction.TakeSelectedText));
        Assert.Equal("Ctrl+Alt+I", taken.Label(CaptAction.AttachClipboardText));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GoesToTheBufferByDefaultAndLeavesWithTheNextManualSend(bool stealth)
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = stealth;
        // Automatic screenshots do not authorize sending text.
        rig.Settings.Current.ActiveProfile.AutoSendScreenshots = true;
        var session = rig.Create();
        session.Prompt = "Объясни";
        Assert.False(session.AutoSendSelection);
        Assert.Null(Take(session, "выделено"));
        Assert.IsType<SelectedText>(Assert.Single(session.Buffer.Texts));
        Assert.Empty(rig.Client.TranscriptCalls);
        Assert.DoesNotContain("выделено", JsonSerializer.Serialize(rig.Settings.Current));
        await session.FlushAsync(new(ApiProvider.Gemini, "speech", "Только речь"), () => { });
        var call = Assert.Single(rig.Client.TranscriptCalls);
        Assert.Equal("Объясни" + Environment.NewLine + Environment.NewLine + "выделено", call.Text);
        Assert.Empty(rig.GeminiClient.TranscriptCalls);
        Assert.False(session.HasAttachments);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AutomaticSendTakesOnlyTheSelection(bool stealth)
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = stealth;
        rig.Settings.Current.ActiveProfile.AutoSendSelection = true;
        var session = rig.Create();
        await session.CaptureAsync(false);
        session.AttachClipboardText("из буфера обмена");
        var starting = 0;
        Assert.True(session.TakeSelection(session.RequestSelection(), "выделено", () => starting++, out var request));
        await request!;
        Assert.Equal(1, starting);
        Assert.Equal("ответ", session.Answer);
        Assert.Empty(rig.Client.Calls);
        var call = Assert.Single(rig.Client.TranscriptCalls);
        Assert.Contains("выделено", call.Text);
        Assert.DoesNotContain("из буфера обмена", call.Text);
        Assert.Equal(session.ActiveSystemPrompt?.Text, call.System);
        Assert.Single(session.Buffer.Screenshots);
        Assert.Equal("из буфера обмена", Assert.Single(session.Buffer.Texts).Text);
    }

    [Fact]
    public async Task ConsentAndProfileMustHoldUntilTheTextArrives()
    {
        var rig = new Harness();
        var profile = rig.Settings.Current.ActiveProfile;
        var session = rig.Create();

        profile.AutoSendSelection = true;
        var allowed = session.RequestSelection();
        profile.AutoSendSelection = false;
        Assert.True(session.TakeSelection(allowed, "отозвано", () => { }, out var request));
        Assert.Null(request);

        var manual = session.RequestSelection();
        profile.AutoSendSelection = true;
        Assert.True(session.TakeSelection(manual, "включено позже", () => { }, out request));
        Assert.Null(request);
        Assert.Equal(2, session.Buffer.Texts.Count);

        var old = session.RequestSelection();
        rig.Settings.Current.AddProfile("second");
        session.RefreshBufferProfile();
        Assert.False(session.AutoSendSelection);
        Assert.False(session.TakeSelection(old, "чужой профиль", () => { }, out request));
        Assert.Null(request);
        Assert.False(session.HasAttachments);
        Assert.False(session.TakeSelection(session.RequestSelection(), " \r\n", () => { }, out _));
        await Task.Yield();
        Assert.Empty(rig.Client.TranscriptCalls);
    }

    [Fact]
    public async Task RepeatedPressDoesNotPayTwiceWhileTheTextIsBeingSent()
    {
        var rig = new Harness();
        rig.Settings.Current.ActiveProfile.AutoSendSelection = true;
        var answer = new TaskCompletionSource<string>();
        rig.Client.RespondText = _ => answer.Task;
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        var first = Take(session, "один")!;
        Assert.True(Take(session, "один")!.IsCompleted);
        var second = Take(session, "два")!;
        Assert.True(Take(session, "два")!.IsCompleted);
        Assert.Equal(1, session.WaitingCount);
        session.Prompt = "Другой вопрос";
        var other = Take(session, "один")!;
        Assert.Equal(2, session.WaitingCount);
        answer.SetResult("ответ");
        await Task.WhenAll(first, second, other);
        Assert.Equal(3, rig.Client.TranscriptCalls.Count);
        await Take(session, "один")!;
        Assert.Equal(4, rig.Client.TranscriptCalls.Count);
    }

    [Fact]
    public async Task FullQueueBlocksOnlyAutomaticSendAndCancelReturnsTheText()
    {
        var rig = new Harness();
        var profile = rig.Settings.Current.ActiveProfile;
        profile.AutoSendSelection = true;
        rig.Client.RespondText = async token => { await Task.Delay(Timeout.Infinite, token); return ""; };
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        for (var i = 0; i <= CaptureSession.MaxWaiting; i++) _ = Take(session, $"текст {i}");
        Assert.False(CaptAction.TakeSelectedText.IsEnabled(session));
        Assert.Contains("Очередь", CaptAction.TakeSelectedText.UnavailableReason(session));
        Assert.False(session.TakeSelection(session.RequestSelection(), "лишний", () => { }, out _));
        profile.AutoSendSelection = false;
        Assert.True(CaptAction.TakeSelectedText.IsEnabled(session));
        session.CancelWaiting();
        Assert.Equal(CaptureSession.MaxWaiting, session.Buffer.Texts.Count);
        session.StopAnalysis();
    }

    [Fact]
    public async Task RejectedTextReturnsToTheBufferAndFailedOneIsRetried()
    {
        var rig = new Harness();
        rig.Settings.Current.ActiveProfile.AutoSendSelection = true;
        var session = rig.Create();
        rig.Client.Respond = () => throw new RequestValidationException("size");
        await Take(session, "большой")!;
        Assert.Equal("большой", Assert.Single(session.Buffer.Texts).Text);
        Assert.True(session.DiscardLast());
        rig.Client.Respond = () => throw new ProviderException("offline");
        await Take(session, "повтор")!;
        Assert.True(session.CanRetryAnalysis);
        rig.Client.Respond = () => "ok";
        await session.RetryAnalysisAsync();
        Assert.Equal("ok", session.Answer);
        Assert.Equal(rig.Client.TranscriptCalls[^2].Text, rig.Client.TranscriptCalls[^1].Text);
    }

    [Fact]
    public void HintFollowsTheSettingAndLostProfileTurnsItOff()
    {
        var rig = new Harness();
        var session = rig.Create();
        Assert.Contains("в буфер Capt", session.SelectionHint);
        var raised = new List<string?>();
        session.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        rig.Settings.Current.ActiveProfile.AutoSendSelection = true;
        session.RefreshBufferProfile();
        Assert.Contains(nameof(CaptureSession.SelectionHint), raised);
        Assert.Contains("сразу в", session.SelectionHint);

        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var store = new JsonSettingsStore(path);
            store.Update(s => s.ActiveProfile.AutoSendSelection = true);
            Assert.True(new JsonSettingsStore(path).Current.ActiveProfile.AutoSendSelection);
            store.Update(s => s.ActiveProfileId = Guid.NewGuid());
            Assert.False(new JsonSettingsStore(path).Current.ActiveProfile.AutoSendSelection);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }
}
