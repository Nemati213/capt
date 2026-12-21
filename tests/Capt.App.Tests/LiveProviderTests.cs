using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Capt.Core;
using Xunit.Abstractions;

namespace Capt.App.Tests;

/// <summary>
/// Paid requests to the real OpenRouter with the key saved by Capt. Skipped unless CAPT_LIVE_OPENROUTER=1.
/// The model comes from CAPT_LIVE_MODEL, then from Capt's settings.
/// Only synthetic text and a generated gradient are sent. The key is never printed.
/// </summary>
public partial class LiveProviderTests(ITestOutputHelper output)
{
    private static bool Enabled => Environment.GetEnvironmentVariable("CAPT_LIVE_OPENROUTER") == "1";

    private static string Key()
    {
        var key = new CredentialKeyStore().Load();
        Assert.False(string.IsNullOrWhiteSpace(key), "Ключ OpenRouter не сохранён в Capt.");
        return key;
    }

    // CAPT_LIVE_MODEL picks another model for the check without touching the user's settings.
    private static string Model()
    {
        if (Environment.GetEnvironmentVariable("CAPT_LIVE_MODEL") is { Length: > 0 } chosen) return chosen.Trim();
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Capt", "settings.json");
        if (!File.Exists(path)) return ChatCompletionClient.DefaultModel;
        using var settings = JsonDocument.Parse(File.ReadAllText(path));
        return settings.RootElement.TryGetProperty("OpenRouterModel", out var model) &&
               model.GetString() is { Length: > 0 } name ? name.Trim() : ChatCompletionClient.DefaultModel;
    }

    private sealed record Run(string Answer, int Updates, TimeSpan? FirstChunk, TimeSpan Total, bool Truncated);

    private async Task<Run> StreamAsync(string text, AnswerLength length, string? system = null)
    {
        var client = new ChatCompletionClient(ApiProvider.OpenRouter);
        var updates = 0;
        var stream = new AnswerStream(() => Interlocked.Increment(ref updates));
        var clock = Stopwatch.StartNew();
        var answer = await client.AnalyzeTextAsync(text, system, Model(), Key(), default, new(length, stream));
        var run = new Run(answer, updates, stream.FirstChunk, clock.Elapsed, stream.Truncated);
        output.WriteLine($"{Model()} · {length}: частей {run.Updates}, первая через {run.FirstChunk?.TotalMilliseconds:0} мс, " +
                         $"всего {run.Total.TotalMilliseconds:0} мс, {run.Answer.Length} знаков, обрезан: {run.Truncated}");
        return run;
    }

    [Fact]
    public async Task TextAnswerArrivesInSeveralParts()
    {
        if (!Enabled) return;
        var run = await StreamAsync("Объясни в 6–8 предложениях, чем поиск в ширину отличается от поиска в глубину.",
            AnswerLength.Normal, "Отвечай по-русски.");

        Assert.True(run.Updates > 1, "Ответ пришёл одним куском, поток не работает.");
        Assert.NotNull(run.FirstChunk);
        Assert.True(run.FirstChunk < run.Total);
        Assert.False(string.IsNullOrWhiteSpace(run.Answer));
    }

    [Fact]
    public async Task LongRequestWithShortLengthReportsHowItEnded()
    {
        if (!Enabled) return;
        var run = await StreamAsync("Перечисли по порядку числа от 1 до 2000 словами, каждое с новой строки. Не сокращай.",
            AnswerLength.Short);

        // The short hint may make the model stop early. A cut at 600 tokens must be reported as truncated.
        output.WriteLine($"Конец ответа: …{run.Answer[Math.Max(0, run.Answer.Length - 60)..].ReplaceLineEndings(" ")}");
        Assert.False(string.IsNullOrWhiteSpace(run.Answer));
    }

    [Fact]
    public async Task StopAfterTheFirstPartKeepsTheReceivedText()
    {
        if (!Enabled) return;
        var client = new ChatCompletionClient(ApiProvider.OpenRouter);
        using var cancel = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        TimeSpan? stoppedAt = null;
        var stream = new AnswerStream(() =>
        {
            if (stoppedAt is not null) return;
            stoppedAt = clock.Elapsed;
            cancel.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.AnalyzeTextAsync(
            "Напиши подробный рассказ из десяти абзацев о маяке.", null, Model(), Key(), cancel.Token,
            new(AnswerLength.Long, stream)));

        var reaction = clock.Elapsed - stoppedAt!.Value;
        output.WriteLine($"Остановка после {stoppedAt.Value.TotalMilliseconds:0} мс, запрос завершён через " +
                         $"{reaction.TotalMilliseconds:0} мс, получено {stream.Text.Length} знаков");
        Assert.True(stream.HasText);
        Assert.True(reaction < TimeSpan.FromSeconds(2), "Чтение потока не прервалось после остановки.");
    }

    /// <summary>Passes the real response through and breaks the connection a number of bytes after answer text appears.</summary>
    private sealed class BreakingHandler(int bytes) : DelegatingHandler(new SocketsHttpHandler { UseCookies = false })
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (response.StatusCode != HttpStatusCode.OK) return response;
            var body = await response.Content.ReadAsStreamAsync(token);
            var content = new StreamContent(new BreakingStream(body, bytes));
            foreach (var header in response.Content.Headers) content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            response.Content = content;
            return response;
        }
    }

    private sealed partial class BreakingStream(Stream inner, int after) : Stream
    {
        private readonly System.Text.StringBuilder _seen = new();
        private int? _left;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (_left <= 0) throw new IOException("Соединение разорвано тестом.");
            var count = await inner.ReadAsync(_left is { } left ? buffer[..Math.Min(buffer.Length, left)] : buffer, token);
            if (_left is not null) _left -= count;
            else
            {
                // Service events come first. Start counting once a part with answer text has passed.
                _seen.Append(System.Text.Encoding.UTF8.GetString(buffer.Span[..count]));
                if (ContentPart().IsMatch(_seen.ToString())) _left = after;
            }
            return count;
        }

        [System.Text.RegularExpressions.GeneratedRegex("\"content\":\"[^\"]")]
        private static partial System.Text.RegularExpressions.Regex ContentPart();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).Result;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task BrokenConnectionKeepsTheReceivedText()
    {
        if (!Enabled) return;
        var client = new ChatCompletionClient(new BreakingHandler(1000), ApiProvider.OpenRouter);
        var stream = new AnswerStream();

        var error = await Assert.ThrowsAsync<ProviderException>(() => client.AnalyzeTextAsync(
            "Напиши подробный рассказ из десяти абзацев о маяке.", null, Model(), Key(), default,
            new(AnswerLength.Long, stream)));

        output.WriteLine($"{error.Message} Получено {stream.Text.Length} знаков.");
        Assert.Contains("прервалась", error.Message);
        Assert.True(stream.HasText, "До обрыва не пришло ни одной части ответа.");
    }

    [Fact]
    public Task ScreenshotAnswerStreamsThroughTheSession() => UiThread.Run(async () =>
    {
        if (!Enabled) return;
        var settings = new MemorySettingsStore();
        settings.Current.OpenRouterModel = Model();
        var client = new ChatCompletionClient(ApiProvider.OpenRouter);
        var session = new CaptureSession(settings, new(new CredentialKeyStore(), client),
            new(new CredentialKeyStore(CredentialKeyStore.GeminiTarget), new ChatCompletionClient(ApiProvider.Gemini)),
            new WindowRenderTests.FakeCapture(), new WindowRenderTests.NoPicker());
        var seen = new List<int>();
        session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CaptureSession.StreamingAnswer) && session.StreamingAnswer is { } text)
                seen.Add(text.Length);
        };
        await session.LoadApiKeyIfNeededAsync();
        Assert.True(session.HasKey, "Ключ OpenRouter не сохранён в Capt.");
        session.Prompt = "Опиши цвета этого изображения в трёх предложениях.";
        await session.CaptureAsync(false);

        await session.SendAsync();

        output.WriteLine($"{session.ResultStatus}. Обновлений окна {seen.Count}, итог {session.Answer?.Length} знаков, " +
                         $"конец {session.Result?.End}");
        Assert.Null(session.ErrorMessage);
        Assert.NotNull(session.Result?.FirstChunk);
        Assert.NotEmpty(seen);
        Assert.Equal(seen, seen.Order());
        Assert.Null(session.StreamingAnswer);
    });
}
