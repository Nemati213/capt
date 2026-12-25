using System.Windows.Threading;
using System.IO;
using Capt.App.Audio;
using Capt.Audio.Transcription;
using Capt.Core;

namespace Capt.App.Tests;

internal sealed class FakeRecording : ISpeechRecording
{
    internal static readonly AudioSource Source = new(1234, DateTime.UnixEpoch, "Player");
    internal static readonly TranscriptLine Phrase = new(0, 1, "Введение в теорию графов", "ru", TimeSpan.Zero);
    public TimeSpan Recorded => TimeSpan.FromSeconds(2);
    public float Gain { get; set; }
    public Exception? Error { get; set; }
    public bool LiveCompleted { get; private set; }
    public double LastBoundary { get; private set; }
    public Func<Task<TranscriptSlice>>? DelayedMark { get; set; }
    private readonly List<TranscriptLine> _pending = [];

    public async Task<TranscriptSlice> MarkAsync()
    {
        var slice = DelayedMark is not null ? await DelayedMark() :
            new TranscriptSlice(LastBoundary, _pending.LastOrDefault()?.End ?? LastBoundary, _pending.ToArray());
        _pending.Clear();
        if (slice.Lines.Count > 0) LastBoundary = slice.End;
        return slice;
    }
    public List<double> RecentRequests { get; } = [];
    public Task<TranscriptSlice> RecentAsync(double seconds)
    {
        RecentRequests.Add(seconds);
        return Task.FromResult(new TranscriptSlice(0, 2, _heard.ToArray()));
    }
    private readonly List<TranscriptLine> _heard = [];
    public Task<IReadOnlyList<TimedText>> TranscribeAsync(float[] samples16k, string language,
        IReadOnlyList<(double Start, double End)> speech, CancellationToken cancellation) =>
        Task.FromResult<IReadOnlyList<TimedText>>([new(0, 1, $"{language}:{samples16k.Length}")]);
    public IReadOnlyList<TranscriptLine> Lines { get; set; } = [Phrase];
    public int Stops { get; private set; }
    public bool WaitForSkip { get; init; }
    public TaskCompletionSource<bool>? FinalResult { get; init; }
    public bool Skipped { get; private set; }
    public Action<TranscriptLine>? Publish { get; private set; }
    public List<AudioSource> Started { get; } = [];

    public Task<ISpeechRecording> Start(AudioSource source, string language, string file,
        Action<TranscriptLine> line, Action<Exception> error)
    {
        Started.Add(source);
        LastBoundary = 0;
        _pending.Clear();
        _heard.Clear();
        Publish = phrase =>
        {
            if (!string.IsNullOrWhiteSpace(phrase.Text))
            {
                _pending.Add(phrase);
                _heard.Add(phrase);
            }
            line(phrase);
        };
        return Task.FromResult<ISpeechRecording>(this);
    }

    public async Task<bool> StopAsync(IProgress<string> progress, CancellationToken skipFinal)
    {
        Stops++;
        LiveCompleted = true;
        progress.Report("Уточняю");
        try
        {
            if (WaitForSkip) await Task.Delay(Timeout.Infinite, skipFinal);
            skipFinal.ThrowIfCancellationRequested();
            if (FinalResult is not null) return await FinalResult.Task.WaitAsync(skipFinal);
            return true;
        }
        finally { Skipped = skipFinal.IsCancellationRequested; }
    }
}

public class RecordingSessionTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task RestartRestoresProfileAndWaitsForMissingSourceBeforeActing(bool stealth, bool analyze) =>
        UiThread.Run(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("capt-profile-restart-");
            try
            {
                var path = Path.Combine(folder.FullName, "settings.json");
                var original = new JsonSettingsStore(path);
                original.Update(s =>
                {
                    s.StealthMode = stealth;
                    var profile = s.AddProfile("Лекция");
                    profile.Language = "en";
                    profile.ProcessName = FakeRecording.Source.ProcessName;
                    profile.TemplateId = "lecture";
                    profile.TranscriptProvider = ApiProvider.Gemini;
                    profile.AfterStop = analyze ? AfterStopAction.SaveAndAnalyze : AfterStopAction.SaveOnly;
                });
                var restored = new JsonSettingsStore(path);
                Assert.Equal(original.Current.ActiveProfileId, restored.Current.ActiveProfileId);
                Assert.Equal(stealth, restored.Current.StealthMode);
                var fake = new FakeRecording();
                var sources = new List<AudioSource> { FakeRecording.Source with { ProcessName = "Other" } };
                var session = new RecordingSession(fake.Start, folder.FullName, restored, () => sources.ToArray());
                try
                {
                    var prompts = 0;
                    var requests = new List<RecordingTranscript>();
                    session.SourceRequired += () => prompts++;
                    session.AnalysisRequested += requests.Add;
                    await session.ToggleAsync();
                    Assert.Equal(1, prompts);
                    Assert.Empty(fake.Started);
                    Assert.Empty(requests);
                    sources.Add(FakeRecording.Source);
                    await session.ToggleAsync();
                    Assert.Same(FakeRecording.Source, Assert.Single(fake.Started));
                    Assert.Equal("en", session.Language);
                    Assert.Equal(analyze, session.AnalyzeAfterStop);
                    await session.ToggleAsync();
                    Assert.Equal(analyze ? 1 : 0, requests.Count);
                    if (analyze) Assert.Equal(FakeRecording.Phrase.ToString(), requests[0].Text);
                }
                finally { await session.FinishAsync(); }
            }
            finally { folder.Delete(true); }
        });

    [Fact]
    public void VerifyTargetRequiresSamePidNameAndStartTime()
    {
        using var owner = System.Diagnostics.Process.GetCurrentProcess();
        var source = new AudioSource(owner.Id, owner.StartTime, owner.ProcessName);
        using var target = source.OpenTarget();
        Assert.Equal(owner.Id, target.Id);
        Assert.Throws<SourceUnavailableException>(() => (source with { ProcessStart = DateTime.UnixEpoch }).OpenTarget());
        Assert.Throws<SourceUnavailableException>(() => (source with { ProcessName = "Other" }).OpenTarget());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ToggleResolvesRestartBeforeEachStartAndNeverOnStop(bool stealth) => UiThread.Run(async () =>
    {
        var (capture, settings, _) = WindowRenderTests.CreateSession(stealth);
        var fake = new FakeRecording();
        var old = FakeRecording.Source;
        var restarted = new AudioSource(old.Pid + 1, DateTime.Today, "player");
        var available = new[] { old with { ProcessName = "Other" }, restarted };
        var scans = 0;
        var recording = new RecordingSession(fake.Start, settings: settings, listSources: () => { scans++; return available; });
        recording.Configure(old, "en");
        Assert.True(CaptAction.ToggleRecording.IsEnabled(capture));
        await recording.ToggleAsync();
        Assert.Same(restarted, Assert.Single(fake.Started));
        Assert.Equal("Rec", recording.StatusCode);
        Assert.Equal("en", recording.Language);
        available = [];
        capture.ToggleStealth();
        await recording.ToggleAsync();
        Assert.Equal(1, fake.Stops);
        Assert.Equal(1, scans);
        Assert.Null(recording.StatusCode);
        var previous = recording.CurrentRecording;
        var prompts = 0;
        recording.SourceRequired += () => prompts++;
        await recording.ToggleAsync();
        Assert.Equal(1, prompts);
        Assert.Null(recording.Source);
        Assert.Same(previous, recording.CurrentRecording);
        Assert.Equal(FakeRecording.Phrase.ToString(), recording.CurrentTranscript);
        Assert.Equal(old.ProcessName, recording.PreferredProcessName);
        Assert.Single(fake.Started);
        Assert.Null(capture.Answer);
        await recording.FinishAsync();
    });

    [Fact]
    public Task AutoMatchDoesNotChooseAmongDuplicatesAndConfirmationChecksExactProcess() => UiThread.Run(async () =>
    {
        var settings = new MemorySettingsStore();
        var one = FakeRecording.Source;
        var two = one with { Pid = 5678 };
        var available = new[] { one };
        settings.Current.ActiveProfile.ProcessName = one.ProcessName;
        var fake = new FakeRecording();
        var recording = new RecordingSession(fake.Start, settings: settings, listSources: () => available);
        Assert.Same(one, recording.Source);
        var prompts = 0;
        recording.SourceRequired += () => prompts++;
        available = [one, two];
        await recording.ToggleAsync();
        Assert.Equal(1, prompts);
        Assert.Null(recording.Source);
        var reused = two with { ProcessStart = DateTime.Today };
        available = [one, reused];
        await recording.StartFromProfileAsync(two);
        Assert.Equal(2, prompts);
        Assert.Empty(fake.Started);
        await recording.StartFromProfileAsync(reused);
        Assert.Same(reused, Assert.Single(fake.Started));
        await recording.ToggleAsync();
        await recording.ToggleAsync();
        Assert.Equal([reused, reused], fake.Started);
        Assert.Equal(2, prompts);
        await recording.FinishAsync();
    });

    [Fact]
    public Task DisappearingSourceDuringStartupRequiresANewDecision() => UiThread.Run(async () =>
    {
        var available = new[] { FakeRecording.Source };
        var ready = new TaskCompletionSource<ISpeechRecording>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recording = new RecordingSession((_, _, _, _, _) => ready.Task, listSources: () => available);
        var prompts = 0;
        recording.SourceRequired += () => prompts++;
        recording.Configure(FakeRecording.Source, "auto");
        var start = recording.ToggleAsync();
        Assert.Equal(RecordingPhase.Starting, recording.Phase);
        await recording.ToggleAsync();
        available = [FakeRecording.Source with { Pid = 4567 }];
        ready.SetException(new SourceUnavailableException("Player"));
        await start;
        Assert.Equal(1, prompts);
        Assert.Equal(RecordingPhase.Idle, recording.Phase);
        Assert.Null(recording.ActiveWav);
        Assert.Null(recording.CurrentRecording);
        Assert.Contains("заново", recording.Status);
        await recording.FinishAsync();
    });

    [Fact]
    public Task RepeatedShortcutCannotSkipFinalPass() => UiThread.Run(async () =>
    {
        var fake = new FakeRecording { WaitForSkip = true };
        var recording = new RecordingSession(fake.Start, listSources: () => [FakeRecording.Source]);
        recording.Configure(FakeRecording.Source, "ru");
        await recording.ToggleAsync();
        var stop = recording.ToggleAsync();
        await recording.ToggleAsync();
        await Dispatcher.Yield(DispatcherPriority.Background);
        await recording.ToggleAsync();
        Assert.Equal(RecordingPhase.Refining, recording.Phase);
        Assert.Equal("Fin", recording.StatusCode);
        Assert.Equal(1, fake.Stops);
        Assert.False(stop.IsCompleted);
        await recording.ExecuteAsync();
        await stop;
        Assert.True(fake.Skipped);
        await recording.FinishAsync();
    });

    [Fact]
    public Task RestoresByNameWithoutStartingOrFallingBackToAnotherSource() => UiThread.Run(async () =>
    {
        var settings = new MemorySettingsStore();
        var first = new RecordingSession(settings: settings);
        first.Configure(FakeRecording.Source, "auto");
        Assert.Equal("Player", settings.Current.ActiveProfile.ProcessName);
        await first.FinishAsync();

        var other = new AudioSource(1234, DateTime.Today, "Music");
        var player = new AudioSource(5678, DateTime.Today, "player");
        var available = new List<AudioSource> { other };
        var fake = new FakeRecording();
        var restored = new RecordingSession(fake.Start, settings: settings, listSources: () => available.ToArray());
        Assert.Equal("auto", restored.Language);
        Assert.Null(restored.Source);
        Assert.False(restored.CanExecute);
        Assert.Contains("недоступен", restored.Status);
        restored.SetLanguage("en");
        Assert.Equal("Player", settings.Current.ActiveProfile.ProcessName);
        available.Add(player);
        restored.RefreshSources();
        Assert.Same(player, restored.Source);
        Assert.True(restored.CanExecute);
        Assert.Null(fake.Publish);
        available.Add(FakeRecording.Source);
        restored.LoadProfile();
        Assert.Contains("несколько", restored.Status);
        Assert.False(restored.CanExecute);
        await restored.ExecuteAsync();
        Assert.Null(fake.Publish);
        restored.Configure(player, restored.Language);
        restored.RefreshSources();
        Assert.Same(player, restored.Source);
        await restored.ExecuteAsync();
        restored.Configure(other, "ru");
        restored.SetLanguage("auto");
        Assert.Equal("en", restored.Language);
        Assert.Same(player, restored.Source);
        await restored.FinishAsync();
    });

    [Fact]
    public Task ModeChangeDoesNotInterruptOrSendAndLateCallbacksCannotOverwriteFinalText() => UiThread.Run(async () =>
    {
        var (capture, _, _) = WindowRenderTests.CreateSession();
        var fake = new FakeRecording();
        var recording = new RecordingSession(fake.Start, listSources: () => [FakeRecording.Source]);
        Assert.False(recording.CanExecute);
        recording.Configure(FakeRecording.Source, "ru");
        await recording.ExecuteAsync();
        Assert.NotNull(recording.ActiveWav);
        capture.ToggleStealth();
        Assert.True(capture.IsStealthEnabled);
        fake.Publish!(FakeRecording.Phrase);
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.True(recording.HasTranscript);
        Assert.True(recording.CanSend(capture));
        Assert.Equal(RecordingPhase.Recording, recording.Phase);
        Assert.Equal(0, fake.Stops);
        capture.ToggleStealth();
        Assert.True(recording.CanSend(capture));
        fake.Lines = [FakeRecording.Phrase with { Text = "Чистовой текст" }];
        await recording.ExecuteAsync();
        fake.Publish(FakeRecording.Phrase);
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.Null(capture.Answer);
        Assert.Null(recording.ActiveWav);
        Assert.Equal(RecordingPhase.Idle, recording.Phase);
        Assert.Equal(fake.Lines[0].ToString(), recording.CurrentTranscript);
        recording.ForgetRecording(recording.CurrentRecording!);
        Assert.False(recording.HasTranscript);
        Assert.Null(recording.CurrentRecording);
        await recording.FinishAsync();
    });

    [Fact]
    public Task QuitDuringStartupWaitsAndStopsExactlyOnce() => UiThread.Run(async () =>
    {
        var fake = new FakeRecording();
        var ready = new TaskCompletionSource<ISpeechRecording>(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var recording = new RecordingSession((_, _, _, _, _) => { starts++; return ready.Task; },
            listSources: () => [FakeRecording.Source]);
        recording.Configure(FakeRecording.Source, "ru");
        var start = recording.ExecuteAsync();
        Assert.Same(start, recording.ExecuteAsync());
        var quit = recording.FinishAsync();
        Assert.False(quit.IsCompleted);
        ready.SetResult(fake);
        await quit;
        Assert.Equal(1, starts);
        Assert.Equal(1, fake.Stops);
        Assert.True(fake.Skipped);
        Assert.False(recording.CanExecute);
        Assert.Null(recording.ActiveWav);
    });

    [Fact]
    public Task FailureToRestartKeepsPreviousTextAndEntry() => UiThread.Run(async () =>
    {
        var fake = new FakeRecording();
        var recording = new RecordingSession((source, language, file, line, error) =>
            fake.Stops == 0 ? fake.Start(source, language, file, line, error)
                            : throw new InvalidOperationException("Источник закрыт"), listSources: () => [FakeRecording.Source]);
        recording.Configure(FakeRecording.Source, "ru");
        await recording.ExecuteAsync();
        await recording.ExecuteAsync();
        var previous = recording.CurrentRecording;
        await recording.ExecuteAsync();
        Assert.Same(previous, recording.CurrentRecording);
        Assert.Equal(FakeRecording.Phrase.ToString(), recording.CurrentTranscript);
        Assert.Null(recording.ActiveWav);
        Assert.Contains("Источник закрыт", recording.Status);
        await recording.FinishAsync();
    });

    [Fact]
    public Task RecorderErrorStopsAndSkipKeepsOriginalWithoutWindow() => UiThread.Run(async () =>
    {
        var fake = new FakeRecording { WaitForSkip = true };
        var recording = new RecordingSession(fake.Start, listSources: () => [FakeRecording.Source]);
        recording.Configure(FakeRecording.Source, "ru");
        await recording.ExecuteAsync();
        fake.Error = new InvalidOperationException();
        recording.Tick();
        recording.Tick();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.Equal(RecordingPhase.Refining, recording.Phase);
        await recording.ExecuteAsync();
        await recording.FinishAsync();
        Assert.Equal(1, fake.Stops);
        Assert.True(fake.Skipped);
        Assert.Equal(FakeRecording.Phrase.ToString(), recording.CurrentTranscript);
    });
}
