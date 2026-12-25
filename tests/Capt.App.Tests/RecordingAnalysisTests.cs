using System.IO;
using System.Windows.Threading;
using Capt.App.Audio;
using Capt.App.UI;
using Capt.Audio.Transcription;
using Capt.Core;
using NAudio.Wave;

namespace Capt.App.Tests;

public sealed class RecordingAnalysisTests
{
    private sealed class Client : IAnalysisClient
    {
        public List<(string Text, string? Instruction, string Model, string Key)> Calls { get; } = [];
        public TaskCompletionSource<string>? ScreenshotAnswer { get; set; }
        public int ImageCalls { get; private set; }
        public bool RejectGroup { get; set; }
        public List<(Screenshot[] Images, string Text, string Model)> Groups { get; } = [];

        public Task<string> AnalyzeImagesAsync(IReadOnlyList<Screenshot> images, string prompt, string? systemPrompt,
            string model, string apiKey, CancellationToken cancellationToken, AnswerOptions? options = null)
        {
            Groups.Add((images.ToArray(), prompt, model));
            if (RejectGroup) throw new IOException("Provider unavailable");
            return Task.FromResult("Ответ по вложениям");
        }

        public Task<string> AnalyzeAsync(byte[] jpeg, string prompt, string? systemPrompt, string model,
                                         string apiKey, CancellationToken cancellationToken = default, AnswerOptions? options = null)
        {
            ImageCalls++;
            return ScreenshotAnswer?.Task ?? Task.FromResult("Снимок");
        }

        public Task<string> AnalyzeTextAsync(string text, string? systemPrompt, string model, string apiKey,
                                             CancellationToken cancellationToken = default, AnswerOptions? options = null)
        {
            Calls.Add((text, systemPrompt, model, apiKey));
            return Task.FromResult("Ответ по записи");
        }
    }

    private sealed class SpeechDetector : IVoiceDetector
    {
        public float Probability(float[] frame) => 1;
        public void Reset() { }
        public void Dispose() { }
    }

    private sealed class DelayedRecognizer : IPhraseRecognizer
    {
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Backend => "test";
        public async Task<RecognizedText> RecognizeAsync(float[] samples, string language, string? prompt,
            CancellationToken cancellation)
        {
            await Ready.Task.WaitAsync(cancellation);
            return new(samples[0] > 0 ? "Первая фраза" : "Вторая фраза", language);
        }

        public Task<IReadOnlyList<TimedText>> TranscribeAsync(float[] samples, string language,
            CancellationToken cancellation) => Task.FromResult<IReadOnlyList<TimedText>>(
                [new(.1, .9, samples[samples.Length / 2] > 0 ? "Уточнённое начало" : "Уточнённое окончание")]);
        public void Dispose() { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FailedGroupRetryAndTailSendKeepCompleteRecordingOnDisk(bool stealth) => UiThread.Run(async () =>
    {
        await using var rig = new Rig(stealth, false);
        await rig.StartAsync();
        var client = stealth ? rig.Text : rig.Screens;
        client.RejectGroup = true;
        await rig.Capture.CaptureAsync(false);
        await rig.Capture.CaptureAsync(false);
        var images = rig.Capture.Buffer.Screenshots.ToArray();
        Assert.Equal(2, images.Length);

        var stem = rig.Recording.CurrentRecording!.Stem;
        var wav = stem + ".wav";
        var txt = stem + ".txt";
        var recognizer = new DelayedRecognizer();
        await using var queue = new TranscriptionQueue(recognizer);
        var live = new LiveTranscriber(queue, new SpeechDetector(), 16000, 1, "ru", txt);
        var first = Enumerable.Repeat(.2f, 16000).ToArray();
        var last = Enumerable.Repeat(-.2f, 16000).ToArray();
        await using (live)
        using (var writer = new WaveFileWriter(wav, WaveFormat.CreateIeeeFloatWaveFormat(16000, 1)))
        {
            rig.Fake.DelayedMark = live.MarkAsync;
            writer.WriteSamples(first, 0, first.Length);
            live.OnSamples(first);
            var send = rig.Analysis.SendCurrentAsync();
            var repeat = rig.Analysis.SendCurrentAsync();
            writer.WriteSamples(last, 0, last.Length);
            live.OnSamples(last);
            recognizer.Ready.SetResult();
            await Task.WhenAll(send, repeat).WaitAsync(TimeSpan.FromSeconds(5));
            var failed = Assert.Single(client.Groups);
            Assert.Equal(images, failed.Images);
            Assert.Contains("Первая фраза", failed.Text);
            Assert.DoesNotContain("Вторая фраза", failed.Text);
            Assert.True(rig.Capture.CanRetryAnalysis);
            client.RejectGroup = false;
            await rig.Analysis.RetryAsync();
            Assert.Equal(2, client.Groups.Count);
            Assert.Equal(images, client.Groups[1].Images);
            Assert.Equal(failed.Text, client.Groups[1].Text);
            await live.CompleteAsync();
        }
        var originalAudio = File.ReadAllBytes(wav);
        var refined = await FinalPass.RunAsync(wav, live, queue);
        Assert.NotNull(refined);
        rig.Fake.Lines = refined;
        await rig.Recording.ToggleAsync();
        await rig.Analysis.SendCurrentAsync();
        await rig.Analysis.SendCurrentAsync();
        var lines = File.ReadAllLines(txt);
        Assert.Equal(2, lines.Length);
        Assert.Contains("Уточнённое начало", lines[0]);
        Assert.Contains("Уточнённое окончание", lines[1]);
        Assert.Equal(lines[1], Assert.Single(client.Calls).Text);
        Assert.Equal(lines, rig.Recording.CurrentTranscript.Split(Environment.NewLine));
        Assert.Equal(live.Lines.Select(line => line.ToString()), File.ReadAllLines(stem + ".live.txt"));
        Assert.Equal(originalAudio, File.ReadAllBytes(wav));
        using var audio = new WaveFileReader(wav);
        Assert.Equal(TimeSpan.FromSeconds(2), audio.TotalTime);
    });

    private sealed class Rig : IAsyncDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("capt-analysis-");
        public readonly MemorySettingsStore Settings = new();
        public readonly Client Screens = new(), Text = new();
        public readonly CaptureSession Capture;
        public readonly RecordingSession Recording;
        public readonly FakeRecording Fake;
        public readonly RecordingAnalysis Analysis;
        public int Presentations;

        public Rig(bool stealth, bool analyze, FakeRecording? fake = null)
        {
            Fake = fake ?? new();
            Settings.Current.StealthMode = stealth;
            Settings.Current.GeminiModel = "text-model";
            var profile = Settings.Current.ActiveProfile;
            profile.TranscriptProvider = ApiProvider.Gemini;
            profile.TemplateId = "lecture";
            if (analyze) profile.AfterStop = AfterStopAction.SaveAndAnalyze;
            var keys = new WindowRenderTests.FakeKeys();
            keys.Save("gemini-only");
            Capture = new CaptureSession(Settings, new(new WindowRenderTests.FakeKeys(), Screens), new(keys, Text),
                new WindowRenderTests.FakeCapture(), new WindowRenderTests.NoPicker());
            Recording = new RecordingSession(Fake.Start, _folder.FullName, Settings, () => [FakeRecording.Source]);
            Recording.Configure(FakeRecording.Source, "ru");
            Analysis = new RecordingAnalysis(Capture, Recording, () => Presentations++);
        }

        public async Task StartAsync()
        {
            await Recording.ToggleAsync();
            _folder.CreateSubdirectory("Capt");
            File.WriteAllText(Recording.CurrentRecording!.Stem + ".txt", "Файл тестовой записи");
        }

        public async ValueTask DisposeAsync()
        {
            Analysis.Dispose();
            await Recording.FinishAsync();
            await Analysis.CurrentRequest;
            _folder.Delete(true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LastMinutesGoWithTheQuestionAndLeaveTheMarkInPlace(bool stealth) => UiThread.Run(async () =>
    {
        await using var rig = new Rig(stealth, false);
        var client = stealth ? rig.Text : rig.Screens;
        rig.Settings.Current.ActiveProfile.RecentSeconds = 30;
        Assert.False(rig.Recording.CanSendRecent(rig.Capture));
        await rig.StartAsync();
        rig.Fake.Publish!(FakeRecording.Phrase);
        Assert.True(rig.Recording.CanSendRecent(rig.Capture));
        await rig.Analysis.SendRecentAsync("Что он сказал?", () => { });
        Assert.Equal([30], rig.Fake.RecentRequests);
        Assert.StartsWith("Что он сказал?", client.Calls[^1].Text);
        Assert.Contains(FakeRecording.Phrase.Text, client.Calls[^1].Text);
        await rig.Analysis.SendRecentAsync(null, () => { });
        Assert.DoesNotContain("Что он сказал?", client.Calls[^1].Text);
        Assert.Contains(FakeRecording.Phrase.Text, client.Calls[^1].Text);
        Assert.Equal(0, rig.Fake.LastBoundary);
        // The mark has not moved, so the usual command still sends the same phrase.
        await rig.Analysis.SendCurrentAsync();
        Assert.Equal(3, client.Calls.Count);
        Assert.Contains(FakeRecording.Phrase.Text, client.Calls[^1].Text);
        // A question alone never takes speech that was not asked for.
        await rig.Analysis.AskAsync("Просто вопрос", () => { });
        Assert.Equal("Просто вопрос", rig.Screens.Calls[^1].Text);
        await rig.Recording.ToggleAsync();
        Assert.False(rig.Recording.CanSendRecent(rig.Capture));
        var calls = client.Calls.Count;
        await rig.Analysis.SendRecentAsync("поздно", () => { });
        Assert.Equal(calls, client.Calls.Count);
    });

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public Task EachAutoSendOptionOnlyConsumesItsOwnSource(bool stealth, bool imageAuto, bool textAuto) =>
        UiThread.Run(async () =>
        {
            await using var rig = new Rig(stealth, textAuto);
            rig.Settings.Current.ActiveProfile.AutoSendScreenshots = imageAuto;
            await rig.StartAsync();
            await rig.Capture.CaptureAsync(false);
            Assert.Empty(rig.Text.Calls);
            await rig.Recording.ToggleAsync();
            await rig.Analysis.CurrentRequest;
            Assert.Equal(imageAuto ? 1 : 0, rig.Screens.ImageCalls);
            Assert.Equal(textAuto ? 1 : 0, rig.Text.Calls.Count);
            Assert.Empty(rig.Screens.Calls);
            Assert.Equal(imageAuto ? 0 : 1, rig.Capture.Buffer.Screenshots.Count);
            Assert.Equal(textAuto ? 0 : 1, rig.Capture.Buffer.Transcripts.Count);
            if (!textAuto)
            {
                var buffered = Assert.Single(rig.Capture.Buffer.Transcripts);
                Assert.Equal(rig.Recording.CurrentTranscript, buffered.Text);
                Assert.Same(rig.Recording.CurrentRecording, buffered.Recording);
                await rig.Analysis.SendCurrentAsync();
                Assert.Empty(rig.Capture.Buffer.Transcripts);
                Assert.Empty(rig.Capture.Buffer.Screenshots);
                var manual = stealth ? rig.Text : rig.Screens;
                if (imageAuto) Assert.Single(manual.Calls);
                else Assert.Contains(buffered.Text, Assert.Single(manual.Groups).Text);
            }
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task FlushWithoutRecordingTakesAllImagesExactlyOnce(bool stealth) => UiThread.Run(async () =>
    {
        await using var rig = new Rig(stealth, false);
        Assert.False(rig.Recording.CanSend(rig.Capture));
        await rig.Capture.CaptureAsync(false);
        await rig.Capture.CaptureAsync(false);
        var images = rig.Capture.Buffer.Screenshots.ToArray();
        rig.Capture.Prompt = "Сравни";
        Assert.True(rig.Recording.CanSend(rig.Capture));
        await rig.Analysis.SendCurrentAsync();
        await rig.Analysis.SendCurrentAsync();
        Assert.False(rig.Recording.CanSend(rig.Capture));
        var group = Assert.Single(rig.Screens.Groups);
        Assert.Equal(images, group.Images);
        Assert.Equal("Сравни", group.Text);
        Assert.Empty(rig.Text.Groups);
        Assert.Null(rig.Capture.Screenshot);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task EachMarkerImmediatelyDetachesItsOwnBufferAndPreservesOrder(bool stealth) => UiThread.Run(async () =>
    {
        await using var rig = new Rig(stealth, false);
        await rig.StartAsync();
        var gate = new TaskCompletionSource<TranscriptSlice>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Fake.DelayedMark = () => gate.Task;
        rig.Capture.Prompt = "Первый";
        await rig.Capture.CaptureAsync(false);
        var firstImage = rig.Capture.Screenshot;
        var first = rig.Analysis.SendCurrentAsync();
        Assert.Empty(rig.Capture.Buffer.Screenshots);
        rig.Capture.Prompt = "Второй";
        await rig.Capture.CaptureAsync(false);
        var nextImage = rig.Capture.Screenshot;
        var later = FakeRecording.Phrase with { Start = 1, End = 2, Text = "Следующая часть" };
        rig.Fake.DelayedMark = () => Task.FromResult(new TranscriptSlice(1, 2, [later]));
        var next = rig.Analysis.SendCurrentAsync();
        await rig.Capture.CaptureAsync(false);
        var remaining = rig.Capture.Screenshot;
        var calls = (stealth ? rig.Text : rig.Screens).Groups;
        Assert.Empty(calls);
        gate.SetResult(new(0, 1, [FakeRecording.Phrase]));
        await Task.WhenAll(first, next).WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(2, calls.Count);
        Assert.Same(firstImage, Assert.Single(calls[0].Images));
        Assert.Same(nextImage, Assert.Single(calls[1].Images));
        Assert.StartsWith("Первый", calls[0].Text);
        Assert.DoesNotContain(later.Text, calls[0].Text);
        Assert.StartsWith("Второй", calls[1].Text);
        Assert.Contains(later.Text, calls[1].Text);
        Assert.DoesNotContain(FakeRecording.Phrase.Text, calls[1].Text);
        Assert.Same(remaining, Assert.Single(rig.Capture.Buffer.Screenshots));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DiscardedFinalNeverReturnsThroughTheIdleShortcut(bool clearAll) => UiThread.Run(async () =>
    {
        await using var rig = new Rig(false, false);
        await rig.StartAsync();
        var file = rig.Recording.CurrentRecording!.Stem + ".txt";
        await rig.Recording.ToggleAsync();
        var text = Assert.Single(rig.Capture.Buffer.Transcripts);
        if (clearAll) rig.Capture.ClearBuffer();
        else rig.Capture.Discard(text);
        Assert.False(rig.Recording.CanSend(rig.Capture));
        await rig.Analysis.SendCurrentAsync();
        Assert.Empty(rig.Screens.Calls);
        Assert.Contains(FakeRecording.Phrase.Text, rig.Recording.CurrentTranscript);
        Assert.Equal("Файл тестовой записи", File.ReadAllText(file));
        await rig.StartAsync();
        await rig.Recording.ToggleAsync();
        await rig.Analysis.SendCurrentAsync();
        Assert.Single(rig.Screens.Calls);
    });

    [Fact]
    public Task ExcludingUnassignedFinalDuringRecognitionStillSavesHistory() => UiThread.Run(async () =>
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = new Rig(false, false, new FakeRecording { FinalResult = gate });
        await rig.StartAsync();
        var stop = rig.Recording.ToggleAsync();
        Assert.True(rig.Recording.CanExcludePending);
        rig.Recording.ExcludeFinal(rig.Recording.CurrentRecording!);
        Assert.False(rig.Recording.CanExcludePending);
        Assert.False(rig.Recording.CanSend(rig.Capture));
        gate.SetResult(true);
        await stop;
        await rig.Analysis.SendCurrentAsync();
        Assert.Empty(rig.Screens.Calls);
        Assert.True(rig.Recording.HasTranscript);
        Assert.Empty(rig.Capture.Buffer.Transcripts);
    });

    [Fact]
    public Task ClearingDuringRecognitionOnlyAffectsTheNextBuffer() => UiThread.Run(async () =>
    {
        await using var rig = new Rig(false, false);
        await rig.StartAsync();
        var gate = new TaskCompletionSource<TranscriptSlice>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Fake.DelayedMark = () => gate.Task;
        await rig.Capture.CaptureAsync(false);
        var original = rig.Capture.Screenshot!;
        var send = rig.Analysis.SendCurrentAsync();
        Assert.Contains("до метки", rig.Capture.AnalysisProgress);
        Assert.Contains("Снимки 1", rig.Capture.ActiveBufferLabel);
        await rig.Capture.CaptureAsync(false);
        rig.Capture.ClearBuffer();
        Assert.Empty(rig.Capture.Buffer.Screenshots);
        gate.SetResult(new(0, 1, [FakeRecording.Phrase]));
        await send;
        Assert.Same(original, Assert.Single(Assert.Single(rig.Screens.Groups).Images));
        Assert.Null(rig.Capture.ActiveBufferLabel);
    });

    [Fact]
    public Task SilenceLeavesAnImageOnlyFlushOnItsConfiguredProvider() => UiThread.Run(async () =>
    {
        await using var rig = new Rig(true, false);
        await rig.StartAsync();
        await rig.Capture.CaptureAsync(false);
        await rig.Analysis.SendCurrentAsync();
        Assert.Single(rig.Screens.Groups);
        Assert.Empty(rig.Text.Groups);
        Assert.Empty(rig.Text.Calls);
        Assert.Empty(rig.Capture.Buffer.Screenshots);
    });

    [Fact]
    public Task TwoSavedRecordingsAreSentInOrderWithoutDuplicatingTheLastOne() => UiThread.Run(async () =>
    {
        await using var rig = new Rig(false, false);
        await rig.StartAsync();
        await rig.Recording.ToggleAsync();
        await Task.Delay(20);
        await rig.StartAsync();
        var second = FakeRecording.Phrase with { Text = "Вторая запись" };
        rig.Fake.Lines = [second];
        await rig.Recording.ToggleAsync();
        Assert.Equal(2, rig.Capture.Buffer.Transcripts.Count);
        await rig.Analysis.SendCurrentAsync();
        await rig.Analysis.SendCurrentAsync();
        Assert.Equal(FakeRecording.Phrase + Environment.NewLine + Environment.NewLine + second,
            Assert.Single(rig.Screens.Calls).Text);
        Assert.Empty(rig.Capture.Buffer.Transcripts);
    });

    [Fact]
    public Task SendDuringRefinementKeepsOnlyImagesFromBeforeTheKeypress() => UiThread.Run(async () =>
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = new Rig(true, false, new FakeRecording { FinalResult = gate });
        await rig.StartAsync();
        await rig.Capture.CaptureAsync(false);
        var before = rig.Capture.Screenshot;
        var stop = rig.Recording.ToggleAsync();
        await rig.Analysis.SendCurrentAsync();
        await rig.Capture.CaptureAsync(false);
        var after = rig.Capture.Screenshot;
        Assert.Empty(rig.Text.Groups);
        gate.SetResult(true);
        await stop;
        await rig.Analysis.CurrentRequest;
        var group = Assert.Single(rig.Text.Groups);
        Assert.Same(before, Assert.Single(group.Images));
        Assert.Contains(FakeRecording.Phrase.Text, group.Text);
        Assert.Same(after, Assert.Single(rig.Capture.Buffer.Screenshots));
        await rig.Analysis.SendCurrentAsync();
        Assert.Same(after, Assert.Single(Assert.Single(rig.Screens.Groups).Images));
        Assert.Single(rig.Text.Groups);
    });

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public Task OnlyExplicitOptInSendsOnceAfterLastPhraseAndFinalPass(bool stealth, bool analyze) =>
        UiThread.Run(async () =>
        {
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var rig = new Rig(stealth, analyze, new FakeRecording { FinalResult = result });
            await rig.StartAsync();
            rig.Fake.Publish!(FakeRecording.Phrase);
            var stop = rig.Recording.ToggleAsync();
            rig.Fake.Publish(FakeRecording.Phrase with { Text = "Последние слова" });
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Contains("Последние слова", rig.Recording.CurrentTranscript);
            Assert.Empty(rig.Text.Calls);
            rig.Settings.Current.GeminiModel = "changed";
            rig.Settings.Current.ActiveProfile.AfterStop = AfterStopAction.SaveAndAnalyze;
            rig.Settings.Current.ActiveProfile.TranscriptProvider = ApiProvider.OpenRouter;
            rig.Fake.Lines = [FakeRecording.Phrase with { Text = "Полная чистовая расшифровка" }];
            result.SetResult(true);
            await stop;
            await rig.Analysis.CurrentRequest;
            Assert.Empty(rig.Screens.Calls);
            Assert.Equal(ApiProvider.OpenRouter, rig.Capture.Provider);
            Assert.Equal("default", rig.Capture.SelectedTemplate.Id);
            Assert.Equal(analyze ? 1 : 0, rig.Presentations);
            if (!analyze)
            {
                Assert.Empty(rig.Text.Calls);
                Assert.Null(rig.Capture.Answer);
                return;
            }
            var call = Assert.Single(rig.Text.Calls);
            Assert.Equal(rig.Fake.Lines[0].ToString(), call.Text);
            Assert.Equal("gemini-only", call.Key);
            Assert.Equal("text-model", call.Model);
            Assert.Contains("формулы", call.Instruction);
            Assert.Equal("Ответ по записи", rig.Capture.Answer);
            var source = Assert.IsType<AnalysisSource.Transcript>(rig.Capture.Result!.Source);
            Assert.Same(rig.Recording.CurrentRecording, source.Recording);
            Assert.Equal(stealth ? StealthStatus.Ready : (StealthStatus?)null, rig.Capture.StealthStatus);
            Assert.StartsWith(rig.Recording.CurrentRecording!.Stem + ".summary-", rig.Capture.SavedSummary);
            Assert.Contains("Ответ по записи", File.ReadAllText(rig.Capture.SavedSummary!));
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TrayCanCancelAndRetryScreenshotWhileRecording(bool stealth) => UiThread.Run(async () =>
    {
        await using var rig = new Rig(stealth, analyze: false);
        await rig.StartAsync();
        await rig.Capture.LoadApiKeyIfNeededAsync();
        rig.Screens.ScreenshotAnswer = new();
        rig.Settings.Current.ActiveProfile.AutoSendScreenshots = stealth;
        if (!stealth) await rig.Capture.CaptureAsync(false);
        Task running = stealth ? rig.Capture.CaptureAsync(false) : rig.Capture.SendAsync();
        rig.Analysis.CancelCurrent();
        rig.Fake.Publish!(FakeRecording.Phrase);
        rig.Screens.ScreenshotAnswer.SetResult("Запоздалый ответ");
        await running;
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.Null(rig.Capture.Result);
        Assert.True(rig.Capture.CanRetryAnalysis);
        rig.Screens.ScreenshotAnswer = null;
        await rig.Analysis.RetryAsync();
        Assert.Equal("Снимок", rig.Capture.Answer);
        Assert.Equal(RecordingPhase.Recording, rig.Recording.Phase);
        Assert.Contains(FakeRecording.Phrase.Text, rig.Recording.CurrentTranscript);
        Assert.Empty(rig.Text.Calls);
    });

    [Fact]
    public Task PreviousRecordingAnswerCanBeReadWithoutResendingAndIsForgottenOnRemoval() => UiThread.Run(async () =>
    {
        await using var rig = new Rig(stealth: true, analyze: true);
        using var router = new OutputRouter(rig.Capture, rig.Recording, rig.Settings);
        await rig.StartAsync();
        await rig.Recording.ToggleAsync();
        await rig.Analysis.CurrentRequest;
        var entry = rig.Recording.CurrentRecording!;
        Assert.Equal(entry.Stem, router.Selected!.Recording);
        rig.Settings.Current.ActiveProfile.AutoSendScreenshots = true;
        await rig.Capture.CaptureAsync(false);
        router.ShowAnswer(true);
        Assert.Equal("ИИ по записи", router.Selected!.Label);
        Assert.Single(rig.Text.Calls);
        rig.Recording.ForgetRecording(entry);
        Assert.False(router.CanGoBack);
        Assert.Equal("ИИ по снимку", router.Selected!.Label);
        Assert.Single(rig.Text.Calls);
    });

    [Fact]
    public Task ExplicitLiveSendExcludesLaterAudioAndKeepsRecording() => UiThread.Run(async () =>
    {
        await using var rig = new Rig(stealth: true, analyze: false);
        await rig.StartAsync();
        rig.Fake.Publish!(FakeRecording.Phrase with { Text = "  " });
        await Dispatcher.Yield(DispatcherPriority.Background);
        await rig.Analysis.SendCurrentAsync();
        Assert.False(rig.Recording.HasTranscript);
        Assert.Empty(rig.Text.Calls);
        rig.Fake.Publish(FakeRecording.Phrase);
        await Dispatcher.Yield(DispatcherPriority.Background);
        var request = rig.Analysis.SendCurrentAsync();
        var later = FakeRecording.Phrase with { Start = 1, End = 2, Text = "Поздняя фраза" };
        rig.Fake.Publish(later);
        rig.Fake.Lines = [FakeRecording.Phrase, later];
        await request;
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.Equal(FakeRecording.Phrase + Environment.NewLine, Assert.Single(rig.Text.Calls).Text);
        Assert.Contains("Поздняя фраза", rig.Recording.CurrentTranscript);
        Assert.Equal(RecordingPhase.Recording, rig.Recording.Phase);
        await rig.Recording.ToggleAsync();
        Assert.Single(rig.Text.Calls);
        Assert.True(rig.Recording.CanSend(rig.Capture));
        Assert.Equal(later.ToString(), rig.Recording.RemainingTranscript);
        Assert.Equal(new SpeechInterval(1, 2), Assert.Single(rig.Capture.Buffer.Transcripts).Interval);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SendBeforeFirstCallbackReservesItsPlaceAndFreezesTarget(bool stealth) => UiThread.Run(async () =>
    {
        await using var rig = new Rig(stealth, false);
        await rig.StartAsync();
        var first = new TaskCompletionSource<TranscriptSlice>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Fake.DelayedMark = () => first.Task;
        Assert.False(rig.Recording.HasTranscript);
        Assert.True(rig.Recording.CanSend(rig.Capture));
        var a = rig.Analysis.SendCurrentAsync();
        Assert.Contains("до метки", rig.Capture.AnalysisProgress);
        rig.Settings.Current.GeminiModel = "later";
        var later = FakeRecording.Phrase with { Start = 1, End = 2, Text = "Следующий вопрос" };
        rig.Fake.DelayedMark = () => Task.FromResult(new TranscriptSlice(1, 2, [later]));
        var b = rig.Analysis.SendCurrentAsync();
        Assert.Equal(1, rig.Capture.WaitingCount);
        Assert.Equal(0, rig.Presentations);
        first.SetResult(new(0, 1, [FakeRecording.Phrase]));
        await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(4));
        var calls = (stealth ? rig.Text : rig.Screens).Calls;
        Assert.Equal([FakeRecording.Phrase + Environment.NewLine, later + Environment.NewLine], calls.Select(c => c.Text));
        Assert.Empty((stealth ? rig.Screens : rig.Text).Calls);
        if (stealth) Assert.Equal("text-model", calls[0].Model);
        Assert.Equal(RecordingPhase.Recording, rig.Recording.Phase);
    });

    [Theory]
    [InlineData("cancel")]
    [InlineData("empty")]
    [InlineData("error")]
    public Task InterruptedOrEmptyMarkerDoesNotSendOrStopRecording(string reason) => UiThread.Run(async () =>
    {
        await using var rig = new Rig(true, false);
        await rig.StartAsync();
        var gate = new TaskCompletionSource<TranscriptSlice>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Fake.DelayedMark = () => gate.Task;
        var pending = rig.Analysis.SendCurrentAsync();
        if (reason == "cancel") rig.Analysis.CancelCurrent();
        if (reason == "error") gate.SetException(new IOException("ошибка речи"));
        else gate.SetResult(new(0, 1, reason == "empty" ? [] : [FakeRecording.Phrase]));
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(rig.Text.Calls);
        Assert.Empty(rig.Screens.Calls);
        Assert.Equal(0, rig.Presentations);
        Assert.True(rig.Capture.IsIdle);
        Assert.NotNull(rig.Capture.QueueNotice);
        Assert.Equal(RecordingPhase.Recording, rig.Recording.Phase);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task SavedTextIsCompleteButOnlyTailIsSentAfterStop(bool stealth, bool auto) => UiThread.Run(async () =>
    {
        await using var rig = new Rig(stealth, auto);
        await rig.StartAsync();
        rig.Fake.Publish!(FakeRecording.Phrase);
        await rig.Analysis.SendCurrentAsync();
        var initial = FakeRecording.Phrase with { Text = "Уточнённая первая фраза" };
        var tail = initial with { Start = 1, End = 3, Text = "Новые слова" };
        rig.Fake.Lines = [initial, tail];
        await rig.Recording.ToggleAsync();
        if (!auto) Assert.Equal(tail.ToString(), Assert.Single(rig.Capture.Buffer.Transcripts).Text);
        await rig.Analysis.SendCurrentAsync();
        await rig.Analysis.CurrentRequest;
        await rig.Analysis.SendCurrentAsync();
        Assert.Equal(2, rig.Text.Calls.Count + rig.Screens.Calls.Count);
        Assert.Equal(tail.ToString(), (auto || stealth ? rig.Text : rig.Screens).Calls.Last().Text);
        Assert.Empty(rig.Capture.Buffer.Transcripts);
        Assert.Contains(initial.Text, rig.Recording.CurrentTranscript);
        Assert.Contains(tail.Text, rig.Recording.CurrentTranscript);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NoReplayAfterFinalMarkAndNextRecordingStartsFromZero(bool stealth) => UiThread.Run(async () =>
    {
        await using var rig = new Rig(stealth, true);
        await rig.StartAsync();
        rig.Fake.Publish!(FakeRecording.Phrase);
        await rig.Analysis.SendCurrentAsync();
        await rig.Recording.ToggleAsync();
        await rig.Analysis.CurrentRequest;
        Assert.False(rig.Recording.CanSend(rig.Capture));
        Assert.Equal(1, rig.Text.Calls.Count + rig.Screens.Calls.Count);
        Assert.Empty(rig.Capture.Buffer.Transcripts);
        Assert.True(rig.Recording.HasTranscript);
        await rig.StartAsync();
        await rig.Recording.ToggleAsync();
        await rig.Analysis.CurrentRequest;
        Assert.Equal(2, rig.Text.Calls.Count + rig.Screens.Calls.Count);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ManualSendAfterStopUsesFinalTextOnce(bool stealth) => UiThread.Run(async () =>
    {
        await using var rig = new Rig(stealth, analyze: false);
        await rig.StartAsync();
        rig.Fake.Lines = [FakeRecording.Phrase with { Text = "Итоговый текст" }];
        await rig.Recording.ToggleAsync();
        Assert.Empty(rig.Text.Calls);
        Assert.Empty(rig.Screens.Calls);
        Assert.True(rig.Recording.CanSend(rig.Capture));
        var first = rig.Analysis.SendCurrentAsync();
        await rig.Analysis.SendCurrentAsync();
        await first;
        await rig.Analysis.SendCurrentAsync();
        Assert.Equal(rig.Fake.Lines[0].ToString(), Assert.Single(stealth ? rig.Text.Calls : rig.Screens.Calls).Text);
        Assert.Empty(stealth ? rig.Screens.Calls : rig.Text.Calls);
        Assert.False(rig.Recording.CanSend(rig.Capture));
        Assert.Equal(1, rig.Presentations);
    });

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public Task SendDuringStopWaitsForFinalLinesAndCoalescesWithAutoSend(bool stealth, bool auto) =>
        UiThread.Run(async () =>
        {
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var rig = new Rig(stealth, auto, new FakeRecording { FinalResult = ready });
            await rig.StartAsync();
            var stop = rig.Recording.ToggleAsync();
            Assert.False(rig.Recording.HasTranscript);
            Assert.Equal(!auto, rig.Recording.CanSend(rig.Capture));
            await rig.Analysis.SendCurrentAsync();
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Equal(RecordingPhase.Refining, rig.Recording.Phase);
            Assert.True(rig.Recording.AnalyzeAfterStop);
            Assert.False(rig.Recording.CanSend(rig.Capture));
            await rig.Analysis.SendCurrentAsync();
            Assert.Empty(rig.Text.Calls);
            Assert.Empty(rig.Screens.Calls);
            rig.Capture.ToggleStealth();
            rig.Settings.Current.GeminiModel = "later";
            rig.Fake.Lines = [FakeRecording.Phrase with { Text = "Получено после нажатия" }];
            ready.SetResult(true);
            await stop;
            await rig.Analysis.CurrentRequest;
            await rig.Analysis.SendCurrentAsync();
            var profile = stealth || auto;
            var call = Assert.Single(profile ? rig.Text.Calls : rig.Screens.Calls);
            Assert.Equal(rig.Fake.Lines[0].ToString(), call.Text);
            if (profile) Assert.Equal("text-model", call.Model);
            Assert.Empty(profile ? rig.Screens.Calls : rig.Text.Calls);
            Assert.Equal(1, rig.Presentations);
        });

    [Theory]
    [InlineData("cancel")]
    [InlineData("skip")]
    [InlineData("empty")]
    [InlineData("error")]
    [InlineData("quit")]
    public Task DeferredSendNeverFallsBackSilentlyOnInterruption(string reason) => UiThread.Run(async () =>
    {
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = new Rig(true, false, new FakeRecording { FinalResult = ready });
        await rig.StartAsync();
        var stop = rig.Recording.ToggleAsync();
        await Dispatcher.Yield(DispatcherPriority.Background);
        await rig.Analysis.SendCurrentAsync();
        Assert.True(rig.Recording.AnalyzeAfterStop);
        if (reason == "cancel") rig.Recording.KeepThisRecordingLocal();
        if (reason == "skip") await rig.Recording.ExecuteAsync();
        if (reason == "empty") rig.Fake.Lines = [];
        if (reason == "quit") await rig.Recording.FinishAsync();
        if (reason == "error") ready.SetException(new IOException("Уточнение прервано"));
        else ready.SetResult(true);
        await stop;
        await rig.Analysis.CurrentRequest;
        Assert.Empty(rig.Text.Calls);
        Assert.Empty(rig.Screens.Calls);
        Assert.False(rig.Recording.AnalyzeAfterStop);
    });

    [Theory]
    [InlineData("empty")]
    [InlineData("blank")]
    [InlineData("quit")]
    [InlineData("error")]
    [InlineData("skip")]
    [InlineData("invalid")]
    [InlineData("failure")]
    [InlineData("local")]
    public Task NoAutomaticRequestOnEmptyTextOrInterruptedRecording(string reason) => UiThread.Run(async () =>
    {
        var fake = new FakeRecording { WaitForSkip = reason == "skip", FinalResult = reason == "failure" ? new() : null };
        await using var rig = new Rig(stealth: true, analyze: true, fake);
        if (reason == "empty") fake.Lines = [];
        if (reason == "blank") fake.Lines = [FakeRecording.Phrase with { Text = "  " }];
        if (reason == "invalid") rig.Settings.Current.ActiveProfile.TemplateId = "missing";
        await rig.StartAsync();
        if (reason == "local")
        {
            rig.Recording.KeepThisRecordingLocal();
            Assert.False(rig.Recording.AnalyzeAfterStop);
            Assert.Equal(AfterStopAction.SaveAndAnalyze, rig.Settings.Current.ActiveProfile.AfterStop);
        }
        if (reason == "quit") await rig.Recording.FinishAsync();
        else if (reason == "error")
        {
            fake.Error = new IOException();
            rig.Recording.Tick();
        }
        else
        {
            var stop = rig.Recording.ToggleAsync();
            if (reason == "skip")
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                await rig.Recording.ExecuteAsync();
            }
            fake.FinalResult?.SetException(new IOException("Ошибка уточнения"));
            await stop;
        }
        await rig.Analysis.CurrentRequest;
        Assert.Equal(0, rig.Presentations);
        Assert.Empty(rig.Text.Calls);
        Assert.Empty(rig.Screens.Calls);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ScreenshotInterruptionPreservesQueuedSnapshotAndLaterPhrases(bool stealth, bool cancel) =>
        UiThread.Run(async () =>
        {
            await using var rig = new Rig(stealth, analyze: true);
            await rig.StartAsync();
            await rig.Capture.LoadApiKeyIfNeededAsync();
            rig.Fake.Publish!(FakeRecording.Phrase);
            await Dispatcher.Yield(DispatcherPriority.Background);
            var original = rig.Recording.CurrentTranscript;
            rig.Screens.ScreenshotAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Settings.Current.ActiveProfile.AutoSendScreenshots = stealth;
            if (!stealth) await rig.Capture.CaptureAsync(false);
            Task image = stealth ? rig.Capture.CaptureAsync(false) : rig.Capture.SendAsync();
            var manual = rig.Analysis.SendCurrentAsync();
            await rig.Analysis.SendCurrentAsync().WaitAsync(TimeSpan.FromSeconds(3));
            var later = FakeRecording.Phrase with { Start = 2, End = 3, Text = "После снимка" };
            rig.Fake.Publish(later);
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Equal(1, rig.Capture.WaitingCount);
            Assert.Empty(rig.Text.Calls);
            Assert.Empty(rig.Screens.Calls);
            if (cancel)
            {
                rig.Analysis.CancelCurrent();
                rig.Screens.ScreenshotAnswer.SetResult("Запоздалый результат");
            }
            else rig.Screens.ScreenshotAnswer.SetException(new ProviderException("Нет сети"));
            await Task.WhenAll(image, manual).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(original, Assert.Single(stealth ? rig.Text.Calls : rig.Screens.Calls).Text);
            Assert.Contains(cancel ? "отменён" : "Нет сети", rig.Capture.QueueNotice);
            Assert.Equal(RecordingPhase.Recording, rig.Recording.Phase);
            Assert.Equal(0, rig.Fake.Stops);
            Assert.Contains(later.Text, rig.Recording.CurrentTranscript);
            var last = later with { Start = 4, End = 5, Text = "Последняя фраза" };
            rig.Fake.Publish(last);
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Contains(last.Text, rig.Recording.CurrentTranscript);
            rig.Fake.Lines = [FakeRecording.Phrase, later, last];
            await rig.Recording.ToggleAsync();
            await rig.Analysis.CurrentRequest.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, rig.Fake.Stops);
            Assert.Equal(string.Join(Environment.NewLine, later, last), rig.Text.Calls.Last().Text);
            Assert.Equal(string.Join(Environment.NewLine, rig.Fake.Lines), rig.Recording.CurrentTranscript);
            Assert.Equal(2, rig.Text.Calls.Count + rig.Screens.Calls.Count);
            Assert.True(rig.Capture.IsIdle);
        });

    [Theory]
    [InlineData("send")]
    [InlineData("remove")]
    [InlineData("cancel")]
    [InlineData("quit")]
    public Task BusyScreenshotDefersRetainedLiveText(string action) => UiThread.Run(async () =>
    {
        var result = new TaskCompletionSource<bool>();
        await using var rig = new Rig(true, true, new FakeRecording { FinalResult = result });
        await rig.StartAsync();
        rig.Screens.ScreenshotAnswer = new();
        rig.Settings.Current.ActiveProfile.AutoSendScreenshots = true;
        var screenshot = rig.Capture.CaptureAsync(false);
        result.SetResult(false);
        await rig.Recording.ToggleAsync();
        Assert.Equal(1, rig.Analysis.WaitingCount);
        Assert.Empty(rig.Text.Calls);
        var entry = rig.Recording.CurrentRecording!;
        if (action == "remove") rig.Recording.ForgetRecording(entry);
        if (action == "cancel") rig.Analysis.CancelWaiting();
        if (action == "quit") rig.Analysis.Dispose();
        rig.Screens.ScreenshotAnswer.SetResult("Ответ на снимок");
        await screenshot;
        await Dispatcher.Yield(DispatcherPriority.Background);
        await rig.Analysis.CurrentRequest;
        Assert.Equal(0, rig.Analysis.WaitingCount);
        Assert.Equal(action == "send" ? 1 : 0, rig.Text.Calls.Count);
        Assert.Equal(action == "send" ? "Ответ по записи" : "Ответ на снимок", rig.Capture.Answer);
        if (action == "send") Assert.Equal(FakeRecording.Phrase.ToString(), rig.Text.Calls[0].Text);
    });
}
