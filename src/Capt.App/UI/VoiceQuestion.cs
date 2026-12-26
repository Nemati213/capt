using Capt.App.Audio;
using Capt.Audio;

namespace Capt.App.UI;

internal interface IMicrophone : IDisposable
{
    TimeSpan Length { get; }
    /// <summary>Switches the microphone off and returns 16 kHz mono speech.</summary>
    float[] Finish();
}

internal sealed class Microphone(MicrophoneRecorder recorder) : IMicrophone
{
    public static Task<IMicrophone> OpenAsync() => Task.Run<IMicrophone>(() => new Microphone(MicrophoneRecorder.Start()));
    public TimeSpan Length => recorder.Length;
    public float[] Finish() => recorder.Finish();
    public void Dispose() => recorder.Dispose();
}

/// <summary>Where the user sees that the microphone is on. Without it the microphone stays off.</summary>
internal interface IVoiceStatus
{
    bool Show(string text);
    /// <summary>Shows what was heard. Returns false when it is already in the typed question or the profile hides it.</summary>
    bool ShowResult(string text);
    bool Follow();
    void Hide();
}

/// <summary>
/// A question spoken while the shortcut is held. The microphone is on only from the press to the release, the sound
/// stays in memory and only the recognized text leaves this class.
/// </summary>
internal sealed class VoiceQuestion(Func<Task<IMicrophone>> open, IVoiceRecognizer recognizer, IVoiceStatus status,
                                    Func<bool> held) : IDisposable
{
    internal const string Opening = "Включаю микрофон…";
    internal const string Listening = "Слушаю. Отпустите клавиши, когда договорите";
    internal const string Loading = "Загружаю модель распознавания…";
    internal const string Recognizing = "Распознаю вопрос…";
    internal const string Hidden = "Микрофон не включён: нельзя показать, что он слушает.";
    internal const string TooShort = "Удерживайте сочетание, пока говорите.";
    internal const string NoSpeech = "Речь не распознана. Ничего не отправлено.";
    internal const string Silent = "Микрофон молчит. Проверьте, что он включён и Windows разрешает доступ к нему.";
    internal static readonly TimeSpan Shortest = TimeSpan.FromSeconds(0.4);
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(33), ShowText = TimeSpan.FromSeconds(3);
    private const int ShownLength = 300;

    private CancellationTokenSource? _run;

    /// <summary>The microphone is on or the speech is being recognized.</summary>
    public bool IsActive { get; private set; }

    /// <summary>The recognized question. Runs once for every successful press.</summary>
    public event Action<string>? Recognized;

    /// <summary>The question was not recognized. The message is ready to be shown.</summary>
    public event Action<string>? Failed;

    public Task StartAsync()
    {
        if (IsActive) return Task.CompletedTask;
        // Only the text of the previous question can still be on screen.
        _run?.Cancel();
        var run = _run = new CancellationTokenSource();
        IsActive = true;
        return RunAsync(run);
    }

    /// <summary>Switches the microphone off and drops what was said.</summary>
    public void Cancel() => _run?.Cancel();

    private async Task RunAsync(CancellationTokenSource run)
    {
        string? problem = null;
        try
        {
            problem = await ListenAsync(run.Token) is { } speech ? await RecognizeAsync(speech, run.Token) : TooShort;
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (OperationCanceledException) { problem = "Распознавание прервалось. Повторите вопрос."; }
        catch (HiddenException) { problem = Hidden; }
        catch (MicrophoneException error) { problem = error.Message; }
        catch (Exception error) { problem = "Не удалось распознать вопрос. " + error.GetBaseException().Message; }
        finally
        {
            // A new press may already show its own state.
            if (_run == run)
            {
                IsActive = false;
                status.Hide();
                _run = null;
            }
            run.Dispose();
        }
        if (problem is not null) Failed?.Invoke(problem);
    }

    /// <summary>Returns null when the shortcut was only tapped.</summary>
    private async Task<float[]?> ListenAsync(CancellationToken cancellation)
    {
        Show(Opening);
        recognizer.Prepare();
        using var microphone = await open();
        cancellation.ThrowIfCancellationRequested();
        Show(Listening);
        while (held() && microphone.Length < MicrophoneRecorder.Limit)
        {
            await Task.Delay(Step, cancellation);
            if (!status.Follow()) throw new HiddenException();
        }
        return microphone.Length < Shortest ? null : await Task.Run(microphone.Finish, cancellation);
    }

    private async Task<string?> RecognizeAsync(float[] speech, CancellationToken cancellation)
    {
        // Windows hands out silence instead of an error when access to the microphone is switched off.
        if (Array.TrueForAll(speech, sample => sample == 0)) return Silent;
        var recognition = recognizer.RecognizeAsync(speech, cancellation);
        string? shown = null;
        while (!recognition.IsCompleted)
        {
            var text = recognizer.IsLoading ? Loading : Recognizing;
            if (text != shown) Show(shown = text);
            else if (!status.Follow()) throw new HiddenException();
            await Task.WhenAny(recognition, Task.Delay(Step, CancellationToken.None));
        }
        var question = (await recognition).Trim();
        cancellation.ThrowIfCancellationRequested();
        if (question.Length == 0) return NoSpeech;

        // The question is on its way. Show what was heard, so a mistake can still be cancelled.
        IsActive = false;
        status.Hide();
        Recognized?.Invoke(question);
        if (!status.ShowResult(question.Length <= ShownLength ? question : question[..ShownLength] + "…")) return null;
        for (var left = ShowText; left > TimeSpan.Zero && status.Follow(); left -= Step) await Task.Delay(Step, cancellation);
        return null;
    }

    private void Show(string text)
    {
        if (!status.Show(text)) throw new HiddenException();
    }

    private sealed class HiddenException : Exception;

    public void Dispose()
    {
        Cancel();
        recognizer.Dispose();
    }
}

/// <summary>Shows the state next to the typed question, or in the same place when nothing is being typed.</summary>
internal sealed class VoiceStatus(QuestionTyping typing, ITypedQuestionView view) : IVoiceStatus
{
    public bool Show(string text)
    {
        if (!typing.IsActive) return view.Show(null, text) is null;
        view.Hide();
        typing.Status = text;
        return typing.IsActive;
    }

    public bool ShowResult(string text) => !typing.IsActive && view.ShowsText && view.Show(null, text) is null;

    public bool Follow() => typing.IsActive || view.Follow();

    public void Hide()
    {
        typing.Status = null;
        view.Hide();
    }
}
