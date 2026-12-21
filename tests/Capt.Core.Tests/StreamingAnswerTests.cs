using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Capt.Core;

namespace Capt.Core.Tests;

public class StreamingClientTests
{
    /// <summary>Sends a prepared event stream. Parts after <see cref="Hold"/> wait until it is released.</summary>
    private sealed class EventHandler(params string[] events) : HttpMessageHandler
    {
        public string? RequestBody { get; private set; }
        public TaskCompletionSource? Hold { get; init; }
        public int HoldAfter { get; init; } = int.MaxValue;
        public string MediaType { get; init; } = "text/event-stream";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            RequestBody = await request.Content!.ReadAsStringAsync(token);
            var parts = Channel.CreateUnbounded<byte[]>();
            _ = Task.Run(async () =>
            {
                for (var i = 0; i < events.Length; i++)
                {
                    if (i == HoldAfter && Hold is not null) await Hold.Task;
                    await parts.Writer.WriteAsync(Encoding.UTF8.GetBytes(events[i]));
                }
                parts.Writer.Complete();
            }, CancellationToken.None);
            var content = new StreamContent(new ChannelStream(parts.Reader));
            content.Headers.ContentType = new MediaTypeHeaderValue(MediaType);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    /// <summary>Returns each written part from a separate read, as a network stream would.</summary>
    private sealed class ChannelStream(ChannelReader<byte[]> parts) : Stream
    {
        private byte[] _current = [];
        private int _offset;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (_offset == _current.Length)
            {
                if (!await parts.WaitToReadAsync(token) || !parts.TryRead(out var next)) return 0;
                (_current, _offset) = (next, 0);
            }
            var count = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, default).Result;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static string Delta(string text, string? finish = null) =>
        "data: " + JsonSerializer.Serialize(new
        {
            choices = new[] { new { delta = new { content = text }, finish_reason = finish } }
        }) + "\n\n";

    [Fact]
    public async Task StreamedPartsReachTheStreamAndFormTheAnswer()
    {
        var handler = new EventHandler(": OPENROUTER PROCESSING\n\n", Delta("BFS "), Delta("использует "),
            Delta("очередь.", "stop"), "data: [DONE]\n\n");
        var client = new ChatCompletionClient(handler);
        var parts = new List<string>();
        AnswerStream? stream = null;
        stream = new AnswerStream(() => parts.Add(stream!.Text));

        var answer = await client.AnalyzeTextAsync("лекция", "Кратко", "m", "k", default, new(AnswerLength.Long, stream));

        Assert.Equal("BFS использует очередь.", answer);
        Assert.Equal(["BFS ", "BFS использует ", "BFS использует очередь."], parts);
        Assert.NotNull(stream.FirstChunk);
        Assert.False(stream.Truncated);
        using var body = JsonDocument.Parse(handler.RequestBody!);
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal(4000, body.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task EventSplitAcrossReadsAndCarriageReturnsIsParsed()
    {
        var whole = Delta("Привет, мир", "stop").Replace("\n", "\r\n");
        var handler = new EventHandler(whole[..9], whole[9..20], whole[20..]);
        var stream = new AnswerStream();

        var answer = await new ChatCompletionClient(handler)
            .AnalyzeTextAsync("t", null, "m", "k", default, new(Stream: stream));

        Assert.Equal("Привет, мир", answer);
    }

    [Fact]
    public async Task LengthLimitMarksTheStreamTruncated()
    {
        var handler = new EventHandler(Delta("Начало решения"), Delta("", "length"));
        var stream = new AnswerStream();

        var answer = await new ChatCompletionClient(handler)
            .AnalyzeTextAsync("t", null, "m", "k", default, new(Stream: stream));

        Assert.Equal("Начало решения", answer);
        Assert.True(stream.Truncated);
    }

    [Fact]
    public async Task StreamEndingBeforeFinishIsAnInterruptionWithReceivedText()
    {
        var handler = new EventHandler(Delta("Первая "), Delta("половина"));
        var stream = new AnswerStream();

        var error = await Assert.ThrowsAsync<ProviderException>(() => new ChatCompletionClient(handler)
            .AnalyzeTextAsync("t", null, "m", "k", default, new(Stream: stream)));

        Assert.Contains("прервалась до конца ответа", error.Message);
        Assert.Equal("Первая половина", stream.Text);
    }

    [Fact]
    public async Task ErrorEventInsideTheStreamFailsTheRequest()
    {
        var handler = new EventHandler(Delta("Часть"),
            """data: {"error":{"code":429,"message":"rate"}}""" + "\n\n");
        var stream = new AnswerStream();

        var error = await Assert.ThrowsAsync<ProviderException>(() => new ChatCompletionClient(handler)
            .AnalyzeTextAsync("t", null, "m", "k", default, new(Stream: stream)));

        Assert.Contains("ограничил частоту", error.Message);
        Assert.Equal("Часть", stream.Text);
    }

    [Fact]
    public async Task SilentStreamTimesOutAsInterruption()
    {
        var hold = new TaskCompletionSource();
        var handler = new EventHandler(Delta("Ответ "), Delta("продолжение", "stop")) { Hold = hold, HoldAfter = 1 };
        var client = new ChatCompletionClient(handler) { IdleTimeout = TimeSpan.FromMilliseconds(200) };
        var stream = new AnswerStream();

        var error = await Assert.ThrowsAsync<ProviderException>(() =>
            client.AnalyzeTextAsync("t", null, "m", "k", default, new(Stream: stream)));
        hold.SetResult();

        Assert.Contains("перестал присылать ответ", error.Message);
        Assert.Equal("Ответ ", stream.Text);
    }

    [Fact]
    public async Task CancellationStopsReadingTheStream()
    {
        var hold = new TaskCompletionSource();
        var handler = new EventHandler(Delta("Ответ "), Delta("ещё", "stop")) { Hold = hold, HoldAfter = 1 };
        using var cancel = new CancellationTokenSource();
        var stream = new AnswerStream(() => cancel.Cancel());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ChatCompletionClient(handler)
            .AnalyzeTextAsync("t", null, "m", "k", cancel.Token, new(Stream: stream)));
        hold.SetResult();

        Assert.Equal("Ответ ", stream.Text);
    }

    [Fact]
    public async Task ProviderThatIgnoresStreamingStillFillsTheStream()
    {
        var handler = new EventHandler("""{"choices":[{"message":{"content":"целиком"},"finish_reason":"length"}]}""")
            { MediaType = "application/json" };
        var stream = new AnswerStream();

        var answer = await new ChatCompletionClient(handler)
            .AnalyzeTextAsync("t", null, "m", "k", default, new(Stream: stream));

        Assert.Equal("целиком", answer);
        Assert.Equal("целиком", stream.Text);
        Assert.True(stream.Truncated);
    }

    [Fact]
    public void RefusalOfTheModelDeveloperSuggestsAnotherModel()
    {
        var body = Encoding.UTF8.GetBytes("""{"error":{"code":403,"message":"Blocked by Google AI Studio"}}""");

        var error = Assert.Throws<ProviderException>(() => ChatCompletionClient.ParseResponse(403, body));

        Assert.StartsWith("OpenRouter (403). Blocked by Google AI Studio. Разработчик модели отклонил", error.Message);
        Assert.Contains("модель другого разработчика", error.Message);
    }

    [Fact]
    public async Task ShortAnswerAddsTokenLimitAndHintWithoutStreamingNotes()
    {
        using var shortRequest = ChatCompletionClient.BuildRequest([0xFF, 0xD8], "", null, "m", "sk",
            options: new(AnswerLength.Short));
        using var body = JsonDocument.Parse(await shortRequest.Content!.ReadAsStringAsync());
        var root = body.RootElement;
        Assert.Equal(600, root.GetProperty("max_tokens").GetInt32());
        Assert.False(root.TryGetProperty("stream", out _));
        var messages = root.GetProperty("messages");
        Assert.Equal(AnswerLength.Short.Hint(), messages[0].GetProperty("content").GetString());
        // The hint must not replace the description request for a bare screenshot.
        Assert.Equal(ChatCompletionClient.DescribeFallback,
            messages[1].GetProperty("content")[0].GetProperty("text").GetString());
    }
}

public class StreamingSessionTests
{
    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    private static async Task<CaptureSession> ReadySession(Harness harness)
    {
        var session = harness.Create();
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        return session;
    }

    [Fact]
    public async Task PartsAreShownWhileTheAnswerIsGenerated()
    {
        var harness = new Harness();
        var release = new TaskCompletionSource<string>();
        harness.Client.Stream = async (stream, token) =>
        {
            stream!.Append("Первая часть");
            return await release.Task.WaitAsync(token);
        };
        var session = await ReadySession(harness);

        var send = session.SendAsync();
        await Until(() => session.StreamingAnswer is not null);

        Assert.True(session.IsSending);
        Assert.Equal("Первая часть", session.StreamingAnswer);
        Assert.Equal("Первая часть", session.ResultText);
        Assert.Equal("Остановить ответ", session.CancelAnalysisLabel);
        Assert.Contains("Получаю ответ", session.ResultStatus);
        release.SetResult("Первая часть и вторая");
        await send;

        Assert.Null(session.StreamingAnswer);
        Assert.Equal("Первая часть и вторая", session.Answer);
        Assert.Equal(AnswerEnd.Complete, session.Result!.End);
        Assert.StartsWith("Ответ готов · начало через", session.ResultStatus);
        Assert.False(session.CanRetryAnalysis);
    }

    [Fact]
    public async Task InterruptedAnswerKeepsTextWithMarkerAndAllowsRetry()
    {
        var harness = new Harness();
        harness.Client.Stream = (stream, _) =>
        {
            stream!.Append("Половина ответа");
            throw new ProviderException("Связь с OpenRouter прервалась до конца ответа.");
        };
        var session = await ReadySession(harness);

        await session.SendAsync();

        Assert.Null(session.ErrorMessage);
        Assert.Equal(AnswerEnd.Interrupted, session.Result!.End);
        Assert.Equal("Половина ответа\n\n[Ответ неполный. Связь с OpenRouter прервалась до конца ответа.]", session.Answer);
        Assert.Equal("Ответ неполный", session.ResultStatus);
        Assert.True(session.CanRetryAnalysis);
    }

    [Fact]
    public async Task StopKeepsReceivedTextAndCancelWithoutTextDiscards()
    {
        var harness = new Harness();
        var withText = true;
        harness.Client.Stream = async (stream, token) =>
        {
            if (withText) stream!.Append("Начало");
            await Task.Delay(Timeout.Infinite, token);
            return "";
        };
        var session = await ReadySession(harness);

        var send = session.SendAsync();
        session.CancelAnalysis();
        await send;

        Assert.Equal(AnswerEnd.Stopped, session.Result!.End);
        Assert.Equal("Ответ остановлен", session.ResultStatus);
        Assert.StartsWith("Начало\n\n[Ответ остановлен", session.Answer);
        Assert.True(session.CanRetryAnalysis);

        withText = false;
        await session.CaptureAsync(false);
        send = session.SendAsync();
        Assert.Equal("Отменить запрос", session.CancelAnalysisLabel);
        session.CancelAnalysis();
        await send;

        Assert.Null(session.Answer);
        Assert.Equal("Запрос отменён", session.ResultStatus);
    }

    [Fact]
    public async Task TruncatedAnswerIsCompleteButMarked()
    {
        var harness = new Harness();
        harness.Client.Stream = (stream, _) =>
        {
            stream!.Append("Длинный ответ");
            stream.MarkTruncated();
            return Task.FromResult("Длинный ответ");
        };
        var session = await ReadySession(harness);

        await session.SendAsync();

        Assert.Equal(AnswerEnd.Truncated, session.Result!.End);
        Assert.Equal("Ответ обрезан по длине", session.ResultStatus);
        Assert.Contains("[Ответ обрезан по длине", session.Answer);
        Assert.False(session.CanRetryAnalysis);
    }

    [Fact]
    public async Task ChosenLengthTravelsWithTheRequestAndItsRetry()
    {
        var harness = new Harness();
        var fail = true;
        harness.Client.Respond = () => fail ? throw new ProviderException("сбой") : "ответ";
        var session = await ReadySession(harness);
        session.AnswerLength = AnswerLength.Short;

        await session.SendAsync();
        session.AnswerLength = AnswerLength.Long;
        fail = false;
        await session.RetryAnalysisAsync();

        Assert.Equal(AnswerLength.Long, harness.Settings.Current.AnswerLength);
        Assert.All(harness.Client.Options, options => Assert.Equal(AnswerLength.Short, options!.Length));
        Assert.All(harness.Client.Options, options => Assert.NotNull(options!.Stream));
        Assert.Equal(2, harness.Client.Options.Count);
    }

    [Fact]
    public async Task ProfileTranscriptFreezesLengthAndNotesAreNotStreamed()
    {
        var harness = new Harness();
        harness.Settings.Current.AnswerLength = AnswerLength.Long;
        harness.Settings.Current.AllowTranscriptSplitting = true;
        harness.Client.Respond = () => "заметки";
        var target = TranscriptTarget.Create(harness.Settings.Current, ApiProvider.OpenRouter, TranscriptTemplate.All[0]);
        harness.Settings.Current.AnswerLength = AnswerLength.Short;
        var session = harness.Create();
        var text = string.Join("\n", Enumerable.Repeat(new string('а', 100), 200));

        await session.SendProfileTranscriptAsync(text, RecordingEntry.FromCapt(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(),
            "2026-12-21_10-00-00_000_123.wav")), target);

        Assert.True(harness.Client.Options.Count > 1);
        Assert.All(harness.Client.Options.SkipLast(1), options => Assert.Null(options));
        Assert.Equal(AnswerLength.Long, harness.Client.Options[^1]!.Length);
        Assert.NotNull(harness.Client.Options[^1]!.Stream);
    }
}
