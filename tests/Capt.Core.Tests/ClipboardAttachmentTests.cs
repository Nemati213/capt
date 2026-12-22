using System.Text.Json;
using Capt.Core;

namespace Capt.Core.Tests;

public sealed class ClipboardAttachmentTests
{
    private static RecordingEntry Entry() => RecordingEntry.FromCapt(
        Path.Combine(Path.GetTempPath(), "2026-12-22_01-02-03_000_123.wav"));

    [Fact]
    public void ExistingShortcutSurvivesLayoutUpgrade()
    {
        var map = JsonSerializer.Deserialize<ShortcutMap>("""{"Layout":4,"Settings":"Ctrl+Alt+I"}""")!;
        Assert.Equal("Ctrl+Alt+I", map.Label(CaptAction.Settings));
        Assert.Null(map.Label(CaptAction.AttachClipboardText));
        Assert.Equal("Ctrl+Alt+I", new ShortcutMap().Label(CaptAction.AttachClipboardText));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClipboardAndImageUseImageSettingsEvenAfterSilentMarker(bool stealth)
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = stealth;
        var session = rig.Create();
        session.Prompt = "Проверь стили";
        const string css = "  .кнопка {\r\n\tcolor: red;\r\n}  ";
        Assert.False(session.AttachClipboardText(" \r\n"));
        await session.CaptureAsync(false);
        var image = session.Screenshot;
        Assert.True(session.AttachClipboardText(css));
        Assert.Empty(rig.Client.Calls);
        Assert.DoesNotContain("color", JsonSerializer.Serialize(rig.Settings.Current));
        var pending = new TaskCompletionSource<SpeechFragment>();
        var request = session.FlushAsync(new(ApiProvider.Gemini, "speech", "Только речь"), () => { }, Entry(), pending.Task);
        Assert.False(session.HasAttachments);
        session.AttachClipboardText("следующий");
        session.Prompt = "Изменённый вопрос";
        pending.SetResult(new(""));
        await request;
        var call = Assert.Single(rig.Client.Calls);
        Assert.Equal("Проверь стили" + Environment.NewLine + Environment.NewLine + css, call.Prompt);
        Assert.Equal(session.ActiveSystemPrompt?.Text, call.System);
        Assert.Same(image, Assert.Single(Assert.Single(rig.Client.Batches).Images));
        var menu = Assert.IsType<FollowUpMenu>(session.GetFollowUpMenu());
        Assert.Equal(1, menu.Texts);
        await session.FollowUpAsync(menu.Id, menu.Commands[0]);
        Assert.Equal(2, rig.Client.Calls.Count);
        Assert.Equal(call.Prompt, rig.Client.Calls[1].Prompt);
        Assert.Same(image, Assert.Single(rig.Client.Batches[1].Images));
        Assert.Equal("следующий", Assert.Single(session.Buffer.Texts).Text);
        Assert.Empty(rig.GeminiClient.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AutomaticAndSingleImageSendsLeaveClipboardForManualSend(bool stealth)
    {
        var rig = new Harness();
        rig.Settings.Current.StealthMode = stealth;
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        session.AttachClipboardText("only manual");
        await session.CaptureAsync(false);
        await session.SendAsync();
        rig.Settings.Current.ActiveProfile.AutoSendScreenshots = true;
        session.RefreshBufferProfile();
        await session.CaptureAsync(false);
        Assert.Equal(2, rig.Client.Calls.Count);
        Assert.All(rig.Client.Calls, c => Assert.DoesNotContain("only manual", c.Prompt));
        Assert.True(session.HasAttachments);
        Assert.Empty(session.Buffer.Transcripts);
        await session.FlushAsync(session.ManualTarget, () => { });
        Assert.Contains("only manual", Assert.Single(rig.Client.TranscriptCalls).Text);
        Assert.False(session.HasAttachments);
    }

    [Fact]
    public async Task RejectedRequestRestoresOrderAndRetryKeepsOriginalText()
    {
        var rig = new Harness();
        rig.Settings.Current.OpenRouterFallbackModel = "backup";
        var session = rig.Create();
        session.AttachClipboardText("old");
        await session.CaptureAsync(false);
        var image = session.Screenshot;
        rig.Client.Respond = () => throw new RequestValidationException("size");
        await session.FlushAsync(session.ManualTarget, () => { });
        Assert.Same(image, session.LastAttachment);
        Assert.Equal("old", Assert.Single(session.Buffer.Texts).Text);
        rig.Client.Respond = () => throw new ProviderException("offline");
        await session.FlushAsync(session.ManualTarget, () => { });
        Assert.True(session.CanRetryAnalysis);
        session.AttachClipboardText("new");
        await session.RetryWithFallbackAsync(offer =>
        {
            Assert.Equal(1, offer.Texts);
            Assert.Equal(1, offer.Images);
            return false;
        }, () => { });
        Assert.Equal(2, rig.Client.Calls.Count);
        rig.Client.Respond = () => "ok";
        await session.RetryWithFallbackAsync(_ => true, () => { });
        Assert.Equal("backup", rig.Client.Calls[^1].Model);
        Assert.Equal(3, rig.Client.Calls.Count);
        Assert.All(rig.Client.Calls, c => Assert.Equal(rig.Client.Calls[0].Prompt, c.Prompt));
        Assert.Equal("new", Assert.Single(session.Buffer.Texts).Text);
    }

    [Fact]
    public async Task MixedTextIsOrderedAndDeletingRecordingOnlyRestoresUnrelatedInputs()
    {
        var rig = new Harness();
        var session = rig.Create();
        var entry = Entry();
        session.AttachClipboardText("one");
        session.BufferTranscript(new(entry, "speech"));
        session.AttachClipboardText("two");
        await session.CaptureAsync(false);
        rig.Client.Respond = () => throw new ProviderException("offline");
        await session.FlushAsync(session.ManualTarget, () => { });
        Assert.EndsWith(string.Join(Environment.NewLine + Environment.NewLine, "one", "speech", "two"),
            Assert.Single(rig.Client.Calls).Prompt);
        session.RecordingRemoved(entry);
        Assert.Equal(["one", "two"], session.Buffer.Texts.Select(t => t.Text));
        Assert.Single(session.Buffer.Screenshots);
        Assert.False(session.CanRetryAnalysis);
    }

    [Fact]
    public void IdenticalPastesAreSeparateAndScopedToProfile()
    {
        var rig = new Harness();
        var session = rig.Create();
        var original = rig.Settings.Current.ActiveProfileId;
        session.AttachClipboardText("code");
        var first = session.LastAttachment;
        session.AttachClipboardText("code");
        Assert.True(session.DiscardLast());
        Assert.Same(first, session.LastAttachment);
        rig.Settings.Current.AddProfile("second");
        session.RefreshBufferProfile();
        Assert.False(session.HasAttachments);
        session.AttachClipboardText("new");
        session.ClearBuffer();
        Assert.False(session.HasAttachments);
        rig.Settings.Current.ActiveProfileId = original;
        session.RefreshBufferProfile();
        Assert.Same(first, Assert.Single(session.Buffer.Texts));
    }
}
