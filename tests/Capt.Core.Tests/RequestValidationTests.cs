using System.Net;
using System.Text.Json;
using Capt.Core;

namespace Capt.Core.Tests;

public class RequestValidationTests
{
    private sealed class Transport : HttpMessageHandler
    {
        internal int Lookups, Posts;
        internal HttpStatusCode Status = HttpStatusCode.OK;
        internal string? Payload;
        internal string Catalog = """
            {"data":[
              {"id":"test/vision","architecture":{"input_modalities":["image","text"],"output_modalities":["text"]}},
              {"id":"test/text","architecture":{"input_modalities":["text"],"output_modalities":["text"]}},
              {"id":"test/paint","architecture":{"input_modalities":["image","text"],"output_modalities":["image"]}}
            ]}
            """;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
            {
                Lookups++;
                Assert.Equal("https://openrouter.ai/api/v1/models", request.RequestUri!.AbsoluteUri);
                Assert.Null(request.Headers.Authorization);
                Assert.Null(request.Content);
                return new(HttpStatusCode.OK) { Content = new StringContent(Catalog) };
            }
            Posts++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("test-key", request.Headers.Authorization?.Parameter);
            Payload = await request.Content!.ReadAsStringAsync(token);
            return new(Status)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"готово"}}]}""")
            };
        }
    }

    [Theory]
    [InlineData("test/text")]
    [InlineData("test/paint")]
    [InlineData("test/unknown")]
    public async Task RefusesUnconfirmedImagesButAllowsTextWithoutSendingAttachments(string model)
    {
        var http = new Transport();
        var client = new ChatCompletionClient(http);
        await Assert.ThrowsAsync<RequestValidationException>(() =>
            client.AnalyzeAsync([1], "секрет", null, model, "test-key"));
        Assert.Equal(0, http.Posts);
        Assert.Equal(1, http.Lookups);
        await client.AnalyzeTextAsync("только текст", null, "test/text", "test-key");
        Assert.Equal(1, http.Posts);
        Assert.DoesNotContain("image_url", http.Payload);
    }

    [Fact]
    public async Task CatalogFailureNeverFallsBackToUploadingAndDoesNotPoisonCache()
    {
        var http = new Transport();
        var valid = http.Catalog;
        http.Catalog = "invalid";
        var client = new ChatCompletionClient(http);
        await Assert.ThrowsAsync<RequestValidationException>(() =>
            client.AnalyzeAsync([1], "", null, "test/vision", "test-key"));
        Assert.Equal(0, http.Posts);
        http.Catalog = valid;
        await client.AnalyzeAsync([1], "", null, "test/vision", "test-key");
        await client.AnalyzeAsync([2], "", null, "test/vision", "test-key");
        Assert.Equal(2, http.Lookups);
        Assert.Equal(2, http.Posts);
    }

    [Theory]
    [InlineData(ApiProvider.OpenRouter, "test/text", "test/vision")]
    [InlineData(ApiProvider.Gemini, "gemini-embedding-001", "gemini-2.5-flash")]
    public async Task FallbackChecksVisionBeforeUploadingAndChangesOnlyWireModel(
        ApiProvider provider, string invalid, string valid)
    {
        var http = new Transport { Status = HttpStatusCode.TooManyRequests };
        var connection = new ProviderConnection(new FakeKeyStore("test-key"), new ChatCompletionClient(http, provider));
        var settings = new MemorySettingsStore(new AppSettings { Provider = provider });
        var session = new CaptureSession(settings, connection, connection, new FakeCapture(), new FakePicker());
        session.FallbackModel = invalid;
        await session.CaptureAsync(false);
        await session.FlushAsync(session.ManualTarget, () => { });
        var original = http.Payload!;
        Assert.Contains(session.Model, original);
        Assert.Equal(1, http.Posts);
        http.Status = HttpStatusCode.OK;
        await session.RetryWithFallbackAsync(_ => true);
        Assert.Equal(1, http.Posts);
        Assert.True(session.CanRetryAnalysis);
        Assert.Empty(session.Buffer.Screenshots);
        session.FallbackModel = valid;
        await session.RetryWithFallbackAsync(_ => true);
        Assert.Equal(2, http.Posts);
        Assert.Equal(original.Replace(session.Model, valid), http.Payload);
        Assert.Equal(valid, session.Result?.Model);
        Assert.Equal("готово", session.Answer);
    }

    [Fact]
    public async Task UnsupportedGeminiModelNeverReceivesImages()
    {
        var http = new Transport();
        var client = new ChatCompletionClient(http, ApiProvider.Gemini);
        await Assert.ThrowsAsync<RequestValidationException>(() =>
            client.AnalyzeAsync([1], "", null, "gemini-embedding-001", "test-key"));
        Assert.Equal(0, http.Lookups + http.Posts);
    }

    [Fact]
    public async Task RejectsCombinedBase64SizeBeforeLookingUpModel()
    {
        var http = new Transport();
        var client = new ChatCompletionClient(http);
        var image = new Screenshot(new byte[7_500_001], 1, 1);
        var error = await Assert.ThrowsAsync<RequestValidationException>(() =>
            client.AnalyzeImagesAsync([image, image], "", null, "test/vision", "test-key", default));
        Assert.Contains("20 МБ", error.Message);
        Assert.Equal(0, http.Lookups + http.Posts);
    }

    [Fact]
    public async Task ExactWireSizeIncludesEscapedTextAndSystemInstruction()
    {
        var http = new Transport();
        var client = new ChatCompletionClient(http, ApiProvider.Gemini);
        // The image fits by itself. UTF-8 bytes and JSON escaping push the payload over the limit.
        var bytes = new byte[14_999_250];
        await Assert.ThrowsAsync<RequestValidationException>(() => client.AnalyzeAsync(bytes,
            "a" + new string('\n', 300) + "b", new string('я', 300), ChatCompletionClient.GeminiDefaultModel, "test-key"));
        Assert.Equal(0, http.Posts);
    }

    [Fact]
    public async Task BlockedManualSendCanBeCorrectedWithoutLosingItsAudioOrReplayingItTwice()
    {
        var http = new Transport();
        var connection = new ProviderConnection(new FakeKeyStore("test-key"), new ChatCompletionClient(http));
        var settings = new MemorySettingsStore();
        var session = new CaptureSession(settings, connection, connection, new FakeCapture(), new FakePicker());
        var entry = RecordingEntry.FromCapt(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(),
            "2026-12-19_12-00-00_001_123.wav"));
        session.Model = "test/text";
        await session.CaptureAsync(false);
        var image = session.Screenshot;
        await session.FlushAsync(session.ManualTarget, () => { }, entry, Task.FromResult(new SpeechFragment("до метки", new(0, 3.25))));
        Assert.Equal(0, http.Posts);
        Assert.False(session.CanRetryAnalysis);
        Assert.Same(image, Assert.Single(session.Buffer.Screenshots));
        Assert.False(Assert.Single(session.Buffer.Transcripts).IsFinal);
        Assert.Equal(new SpeechInterval(0, 3.25), session.Buffer.Transcripts[0].Interval);
        session.Model = "test/vision";
        await session.FlushAsync(session.ManualTarget, () => { }, entry, Task.FromResult(new SpeechFragment("следом", new(3.25, 4))));
        Assert.Equal(1, http.Posts);
        Assert.False(session.HasFinalAnalysis(entry));
        Assert.False(session.HasAttachments);
        using var json = JsonDocument.Parse(http.Payload!);
        var content = json.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(2, content.GetArrayLength());
        Assert.Equal("до метки" + Environment.NewLine + Environment.NewLine + "следом",
            content[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task RejectedLiveFragmentSurvivesSeparateAutomaticFinalAnalysis()
    {
        var http = new Transport();
        var connection = new ProviderConnection(new FakeKeyStore("test-key"), new ChatCompletionClient(http));
        var session = new CaptureSession(new MemorySettingsStore(), connection, connection,
            new FakeCapture(), new FakePicker());
        var entry = RecordingEntry.FromCapt(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(),
            "2026-12-19_12-00-00_001_123.wav"));
        session.Model = "test/text";
        await session.CaptureAsync(false);
        await session.FlushAsync(session.ManualTarget, () => { }, entry, Task.FromResult(new SpeechFragment("до метки", new(0, 3.25))));
        await session.SendFinalTranscriptAsync("после метки", entry, session.ManualTarget, () => { });
        Assert.True(session.HasFinalAnalysis(entry));
        Assert.Single(session.Buffer.Screenshots);
        Assert.Equal("до метки", Assert.Single(session.Buffer.Transcripts).Text);
        session.Model = "test/vision";
        await session.FlushAsync(session.ManualTarget, () => { });
        Assert.Equal(2, http.Posts);
        Assert.Contains("до метки", http.Payload);
        Assert.DoesNotContain("после метки", http.Payload);
        Assert.False(session.HasAttachments);
    }

    [Fact]
    public async Task LongPlainTextAndImagesNeverTriggerAutomaticSplitting()
    {
        var http = new Transport();
        var client = new ChatCompletionClient(http);
        var text = new string('x', 30_000);
        await client.AnalyzeTextAsync(text, null, "test/text", "test-key");
        Assert.Equal(1, http.Posts);
        Assert.Contains(text, http.Payload);
        await client.AnalyzeImagesAsync([new([1], 1, 1), new([2], 1, 1)], text, "инструкция",
            "test/vision", "test-key", default);
        Assert.Equal(2, http.Posts);
        Assert.Contains(text, http.Payload);
    }

    [Fact]
    public async Task LongTextStaysInOneRequestUnlessSplittingWasExplicitlyEnabled()
    {
        var rig = new Harness();
        var session = rig.Create();
        var text = new string('я', TranscriptAnalysis.PartSize + 1);
        Assert.False(session.AllowTranscriptSplitting);
        var savedTarget = session.ManualTarget;
        session.AllowTranscriptSplitting = true;
        Assert.True(rig.Create().AllowTranscriptSplitting);
        await session.FlushAsync(savedTarget, () => { }, pending: Task.FromResult(new SpeechFragment(text)));
        Assert.Equal(text, Assert.Single(rig.Client.TranscriptCalls).Text);
        await session.CaptureAsync(false);
        await session.FlushAsync(session.ManualTarget, () => { }, pending: Task.FromResult(new SpeechFragment(text)));
        Assert.Equal(text, Assert.Single(rig.Client.Calls).Prompt);
        Assert.Single(rig.Client.TranscriptCalls);
    }
}
