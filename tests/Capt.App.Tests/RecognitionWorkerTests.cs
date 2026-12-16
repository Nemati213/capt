using System.Diagnostics;
using System.IO;
using Capt.Audio.Transcription;

namespace Capt.App.Tests;

/// <summary>Exercises Capt.exe --speech-worker in the test output or a published directory.</summary>
public class RecognitionWorkerTests
{
    private static string AppDirectory =>
        Environment.GetEnvironmentVariable("CAPT_TEST_PUBLISH_DIR") ?? AppContext.BaseDirectory;
    private static string AppExe => Path.Combine(AppDirectory, "Capt.exe");

    [Fact]
    public async Task PackagedSpeechModelsLoadWithoutExternalFiles()
    {
        var models = SpeechModels.LoadPaths(AppDirectory);
        Assert.True(File.Exists(models.Whisper.TurboPath));
        using var vad = new SileroVad(models.VadPath);
        Assert.InRange(vad.Probability(new float[PhraseSegmenter.FrameSize]), 0f, 1f);
        using var remote = new RemotePhraseRecognizer(AppExe,
            ["--speech-worker", "--cpu", "--small", models.Whisper.SmallPath]);
        await remote.StartAsync();
        Assert.Contains("Whisper small", remote.Backend);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var segments = await remote.TranscribeAsync(new float[16000 * 2], "ru", timeout.Token);
        Assert.All(segments, s => Assert.True(s.Start >= 0 && s.End >= s.Start));
    }

    private static RemotePhraseRecognizer Fake() => new(AppExe, ["--speech-worker", "--fake"], TimeSpan.FromSeconds(30));

    [Fact]
    public async Task RepeatedFiveMinuteBlocksCrossTheWorkerPipe()
    {
        using var remote = Fake();
        await remote.StartAsync();
        var buffer = new float[16000 * 300];
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        for (int i = 0; i < 3; i++)
        {
            var result = await remote.TranscribeAsync(buffer, "ru", timeout.Token);
            Assert.Equal(300, Assert.Single(result).End);
        }
        Assert.Equal(0, remote.Restarts);
    }

    [Fact]
    public async Task RequestsGoThroughThePipesBothWays()
    {
        using var remote = Fake();
        await remote.StartAsync();
        Assert.Equal("fake worker", remote.Backend);

        var text = await remote.RecognizeAsync(new float[16000 * 3], "ru", prompt: null);
        Assert.Equal("ru:48000", text.Text);
        var withPrompt = await remote.RecognizeAsync(new float[10], "en", prompt: "привет, мир");
        Assert.Equal("en:10 after 'привет, мир'", withPrompt.Text);

        var segments = await remote.TranscribeAsync(new float[16000 * 2], "auto");
        var segment = Assert.Single(segments);
        Assert.Equal(2.0, segment.End, 3);
        Assert.Equal("auto:32000", segment.Text);
    }

    [Fact]
    public async Task CrashDuringAPhraseFailsThatPhraseAndTheNextOneRestartsTheWorker()
    {
        using var remote = Fake();
        var notes = new List<string>();
        remote.StatusChanged += notes.Add;
        await remote.StartAsync();
        var firstPid = remote.WorkerProcessId;

        await Assert.ThrowsAsync<WorkerCrashedException>(() => remote.RecognizeAsync(new float[100], "crash", null));
        Assert.Null(remote.WorkerProcessId);

        var after = await remote.RecognizeAsync(new float[100], "ru", null);
        Assert.Equal("ru:100", after.Text);
        Assert.Equal(1, remote.Restarts);
        Assert.NotEqual(firstPid, remote.WorkerProcessId);
        Assert.Contains(notes, n => n.Contains("перезапуска"));
    }

    [Fact]
    public async Task QueueKeepsTranscribingAfterAWorkerCrash()
    {
        var remote = Fake();
        await remote.StartAsync();
        await using var queue = new TranscriptionQueue(remote);
        var vad = new Loud();
        var live = new LiveTranscriber(queue, vad, 16000, 1, "crash");
        var errors = new List<Exception>();
        live.Failed += errors.Add;
        Feed(live, 3, true); Feed(live, 1.5, false);
        await Task.Delay(2000);
        live.Language = "ru";
        Feed(live, 3, true); Feed(live, 1.5, false);
        await live.CompleteAsync();

        Assert.IsType<WorkerCrashedException>(Assert.Single(errors));
        Assert.Equal(["ru:" + live.Lines[0].Text.Split(':')[1]], live.Lines.Select(l => l.Text));
        await live.DisposeAsync();
    }

    [Fact]
    public async Task MissingModelIsReportedAsAStartError()
    {
        using var remote = new RemotePhraseRecognizer(AppExe,
            ["--speech-worker", "--cpu", "--turbo", "nope.bin", "--small", "nope.bin"], TimeSpan.FromSeconds(60));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(remote.StartAsync);
        Assert.Contains("not found", error.Message);
    }

    [Fact]
    public async Task WorkerExitsWhenTheAppGoesAway()
    {
        var remote = Fake();
        await remote.StartAsync();
        var pid = remote.WorkerProcessId!.Value;
        remote.Dispose();
        var gone = false;
        try { gone = Process.GetProcessById(pid).WaitForExit(5000); }
        catch (ArgumentException) { gone = true; } // already exited
        Assert.True(gone);
    }

    private sealed class Loud : IVoiceDetector
    {
        public float Probability(float[] frame) => frame.Any(s => Math.Abs(s) > 0.01f) ? 0.95f : 0.02f;
        public void Reset() { }
        public void Dispose() { }
    }

    private static void Feed(LiveTranscriber live, double seconds, bool loud)
    {
        for (var b = 0; b < (int)Math.Round(seconds * 100); b++)
            live.OnSamples(Enumerable.Repeat(loud ? 0.3f : 0f, 160).ToArray());
    }
}
