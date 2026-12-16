using System.IO;
using System.Windows.Threading;
using Capt.App.Audio;
using Capt.Core;

namespace Capt.App.Tests;

public sealed class RecordingAnalysisTests
{
    private sealed class Client : IAnalysisClient
    {
        public List<(string Text, string? Instruction, string Model, string Key)> Calls { get; } = [];
        public TaskCompletionSource<string>? ScreenshotAnswer { get; set; }

        public Task<string> AnalyzeAsync(byte[] jpeg, string prompt, string? systemPrompt, string model,
                                         string apiKey, CancellationToken cancellationToken = default) =>
            ScreenshotAnswer?.Task ?? Task.FromResult("Снимок");

        public Task<string> AnalyzeTextAsync(string text, string? systemPrompt, string model, string apiKey,
                                             CancellationToken cancellationToken = default)
        {
            Calls.Add((text, systemPrompt, model, apiKey));
            return Task.FromResult("Ответ по записи");
        }
    }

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
            Assert.Equal(stealth ? StealthStatus.Ready : (StealthStatus?)null, rig.Capture.StealthStatus);
            Assert.StartsWith(rig.Recording.CurrentRecording!.Stem + ".summary-", rig.Capture.SavedSummary);
            Assert.Contains("Ответ по записи", File.ReadAllText(rig.Capture.SavedSummary!));
        });

    [Fact]
    public Task ExplicitLiveSendUsesOnlyReadyPhrasesAndKeepsRecording() => UiThread.Run(async () =>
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
        rig.Fake.Publish(FakeRecording.Phrase with { Text = "Поздняя фраза" });
        await request;
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.Equal(FakeRecording.Phrase + Environment.NewLine, Assert.Single(rig.Text.Calls).Text);
        Assert.Contains("Поздняя фраза", rig.Recording.CurrentTranscript);
        Assert.Equal(RecordingPhase.Recording, rig.Recording.Phase);
        await rig.Recording.ToggleAsync();
        await rig.Analysis.SendCurrentAsync();
        Assert.Single(rig.Text.Calls);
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
