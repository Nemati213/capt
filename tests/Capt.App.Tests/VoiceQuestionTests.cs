using Capt.App.Audio;
using Capt.App.UI;
using Capt.Audio;
using Capt.Core;

namespace Capt.App.Tests;

/// <summary>The spoken question with a replaced microphone and model. No sound is captured here.</summary>
public class VoiceQuestionTests
{
    private sealed class FakeMicrophone(Rig rig) : IMicrophone
    {
        public TimeSpan Length => rig.Spoken;
        public float[] Finish() => rig.Samples;
        public void Dispose() => rig.Closed++;
    }

    private sealed class FakeRecognizer : IVoiceRecognizer
    {
        public TaskCompletionSource<string> Text = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Prepared, Calls;
        public bool IsLoading { get; set; }
        public void Prepare() => Prepared++;
        public Task<string> RecognizeAsync(float[] samples16k, CancellationToken cancellation)
        {
            Calls++;
            return Text.Task.WaitAsync(cancellation);
        }
        public void Dispose() { }
    }

    private sealed class FakeStatus : IVoiceStatus
    {
        public readonly List<string> Shown = [];
        public bool Allowed = true, Visible;
        public bool Show(string text)
        {
            if (Allowed) Shown.Add(text);
            return Visible = Allowed;
        }
        public bool ShowResult(string text) => Show(text);
        public bool Follow() => Visible && Allowed;
        public void Hide() => Visible = false;
    }

    private sealed class Rig
    {
        public readonly FakeRecognizer Recognizer = new();
        public readonly FakeStatus Status = new();
        public readonly List<string> Recognized = [], Failed = [];
        public readonly VoiceQuestion Voice;
        public TimeSpan Spoken = TimeSpan.FromSeconds(2);
        public float[] Samples = [0, .1f];
        public Exception? OpenError;
        public bool Held = true;
        public int Opened, Closed;

        public Rig()
        {
            Voice = new(() =>
            {
                Opened++;
                return OpenError is null ? Task.FromResult<IMicrophone>(new FakeMicrophone(this)) : Task.FromException<IMicrophone>(OpenError);
            }, Recognizer, Status, () => Held);
            Voice.Recognized += Recognized.Add;
            Voice.Failed += Failed.Add;
        }

        public async Task Until(Func<bool> condition)
        {
            for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
            Assert.True(condition());
        }
    }

    [Fact]
    public Task MicrophoneIsOnOnlyWhileTheKeysAreHeldAndTheTextComesOnce() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        rig.Recognizer.IsLoading = true;
        var run = rig.Voice.StartAsync();
        await rig.Until(() => rig.Status.Shown.Contains(VoiceQuestion.Listening));
        Assert.Equal((1, 0, 1), (rig.Opened, rig.Closed, rig.Recognizer.Prepared));
        Assert.True(rig.Voice.IsActive);
        await rig.Voice.StartAsync(); // A repeated press changes nothing.
        Assert.Equal(1, rig.Opened);
        rig.Held = false;
        await rig.Until(() => rig.Status.Shown.Contains(VoiceQuestion.Loading));
        Assert.Equal(1, rig.Closed);
        rig.Recognizer.IsLoading = false;
        await rig.Until(() => rig.Status.Shown.Contains(VoiceQuestion.Recognizing));
        rig.Recognizer.Text.SetResult(" Что такое граф? ");
        await rig.Until(() => rig.Recognized.Count > 0);
        Assert.False(rig.Voice.IsActive);
        Assert.Equal("Что такое граф?", rig.Status.Shown[^1]);
        // A new press replaces the shown text at once.
        rig.Spoken = TimeSpan.Zero;
        var second = rig.Voice.StartAsync();
        await Task.WhenAll(run, second);
        Assert.Equal(["Что такое граф?"], rig.Recognized);
        Assert.Equal([VoiceQuestion.TooShort], rig.Failed);
        Assert.False(rig.Status.Visible);
        Assert.Equal((2, 2, 1), (rig.Opened, rig.Closed, rig.Recognizer.Calls));
    });

    [Fact]
    public Task MicrophoneStaysOffWhenItsStateCannotBeShown() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        rig.Status.Allowed = false;
        await rig.Voice.StartAsync();
        Assert.Equal(0, rig.Opened);
        Assert.Equal([VoiceQuestion.Hidden], rig.Failed);

        rig = new Rig();
        var run = rig.Voice.StartAsync();
        await rig.Until(() => rig.Status.Shown.Contains(VoiceQuestion.Listening));
        rig.Status.Allowed = false;
        await run;
        Assert.Equal((1, 0), (rig.Closed, rig.Recognizer.Calls));
        Assert.Empty(rig.Recognized);
    });

    [Fact]
    public Task CancelSilenceAndFailuresSendNothing() => UiThread.Run(async () =>
    {
        async Task Check(Action<Rig> prepare, string? message)
        {
            var rig = new Rig { Held = false };
            prepare(rig);
            await rig.Voice.StartAsync();
            Assert.Empty(rig.Recognized);
            Assert.Equal(message is null ? [] : [message], rig.Failed);
            Assert.False(rig.Voice.IsActive);
            Assert.False(rig.Status.Visible);
            Assert.Equal(rig.OpenError is null ? 1 : 0, rig.Closed);
        }
        await Check(rig => rig.Samples = new float[16_000], VoiceQuestion.Silent);
        await Check(rig => rig.Recognizer.Text.SetResult("  "), VoiceQuestion.NoSpeech);
        await Check(rig => rig.OpenError = new MicrophoneException("Микрофон не найден."), "Микрофон не найден.");
        await Check(rig => rig.Recognizer.Text.SetException(new InvalidOperationException("сбой")), "Не удалось распознать вопрос. сбой");

        foreach (var recognizing in new[] { false, true })
        {
            var rig = new Rig { Held = !recognizing };
            var run = rig.Voice.StartAsync();
            await rig.Until(() => rig.Status.Shown.Contains(recognizing ? VoiceQuestion.Recognizing : VoiceQuestion.Listening));
            rig.Voice.Cancel();
            await run;
            Assert.Empty(rig.Recognized);
            Assert.Empty(rig.Failed);
            Assert.Equal((1, false), (rig.Closed, rig.Voice.IsActive));
        }
    });

    [Fact]
    [Trait("Needs", "Models")]
    public Task RunningRecordingLendsItsModelAndOtherStagesRefuse() => UiThread.Run(async () =>
    {
        var fake = new FakeRecording();
        var settings = new MemorySettingsStore();
        var folder = System.IO.Directory.CreateTempSubdirectory("capt-voice-");
        try
        {
            var recording = new RecordingSession(fake.Start, folder.FullName, settings, () => [FakeRecording.Source]);
            recording.Configure(FakeRecording.Source, "en");
            using var recognizer = new VoiceRecognizer(recording);
            Assert.True(recording.CanRecognizeVoice);
            await recording.ToggleAsync();
            Assert.Equal(RecordingPhase.Recording, recording.Phase);
            recognizer.Prepare();
            Assert.False(recognizer.IsLoading);
            // The real voice detector hears nothing in silence, so the model is not asked at all.
            Assert.Equal("", await recognizer.RecognizeAsync(new float[16_000], CancellationToken.None));
            var segments = await recording.TranscribeAsync(new float[8], recording.Language, [(0, 1)], CancellationToken.None);
            Assert.Equal("en:8", Assert.Single(segments).Text);
            await recording.FinishAsync();
            Assert.False(recording.CanRecognizeVoice);
        }
        finally { folder.Delete(true); }
    });
}
