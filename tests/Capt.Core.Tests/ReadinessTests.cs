using Capt.Core;

namespace Capt.Core.Tests;

public class ReadinessTests
{
    [Fact]
    public async Task DiagnosticDoesNotConsumeInputsOrReplaceTheAnswer()
    {
        var rig = new Harness();
        var session = rig.Create();
        session.Prompt = "private question";
        session.SaveSystemPrompt(new SystemPrompt { Name = "Private", Text = "private instruction" });
        await session.CaptureAsync(false);
        var image = session.Screenshot;
        await session.SendTranscriptAsync("private transcript");
        var answer = session.Result;
        var count = session.Buffer.Screenshots.Count;
        var result = await session.CheckProviderAsync([4, 5, 6], default);
        Assert.Contains("ответ за", result);
        var call = Assert.Single(rig.Client.Calls);
        Assert.Null(call.System);
        Assert.Equal(AnswerLength.Short, rig.Client.Options.Last()?.Length);
        Assert.NotNull(rig.Client.Options.Last()?.Stream);
        Assert.Single(rig.Capture.Regions);
        Assert.DoesNotContain("private", call.Prompt);
        Assert.Equal(session.Model, call.Model);
        Assert.Same(answer, session.Result);
        Assert.Same(image, session.Screenshot);
        Assert.Equal(count, session.Buffer.Screenshots.Count);
        Assert.False(session.CanRetryAnalysis);
    }

    [Fact]
    public async Task LocalCheckReadsTheSavedKeyWithoutSendingAnything()
    {
        var rig = new Harness { Keys = new FakeKeyStore() };
        var session = rig.Create();
        Assert.Contains("сохраните API-ключ", await session.CheckProviderAsync([1], default));
        rig.Keys.Save("sk-test");
        Assert.Contains("не проверялся", await session.CheckProviderAsync(null, default));
        rig.Keys.LoadError = new Exception("secret");
        var error = await session.CheckProviderAsync([1], default);
        Assert.Contains("хранилища", error);
        Assert.DoesNotContain("secret", error);
        Assert.Empty(rig.Client.Calls);
        Assert.Empty(rig.Client.TranscriptCalls);
    }

    [Fact]
    public async Task UnsavedOrExternallyChangedKeysCannotTriggerPaidChecks()
    {
        var rig = new Harness();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        session.DraftApiKey = "draft";
        Assert.Contains("сохраните", await session.CheckProviderAsync([1], default));
        session.DraftApiKey = session.ApiKey;
        rig.Keys.Save("new-key");
        Assert.Contains("изменился", await session.CheckProviderAsync([1], default));
        Assert.Empty(rig.Client.Calls);
    }

    [Theory]
    [InlineData(401, "ключ отклонён")]
    [InlineData(402, "баланс")]
    [InlineData(403, "доступ запрещён")]
    [InlineData(404, "недоступна")]
    [InlineData(429, "лимит")]
    [InlineData(500, "нет ответа")]
    public async Task ProviderFailureDoesNotLeakDetailsOrSetRetry(int status, string message)
    {
        var rig = new Harness();
        var session = rig.Create();
        rig.Client.Respond = () => throw ProviderException.RequestFailed(ApiProvider.OpenRouter, status, "secret");
        var result = await session.CheckProviderAsync([1], default);
        Assert.DoesNotContain("secret", result);
        Assert.Contains(message, result);
        Assert.False(session.CanRetryAnalysis);
        Assert.Null(session.ErrorMessage);
    }

    [Fact]
    public async Task CancellationDiscardsLateAnswerAndUsesOnlySelectedProvider()
    {
        var rig = new Harness();
        rig.GeminiKeys.Save("gemini-key");
        var session = rig.Create();
        await session.SelectProviderAsync(ApiProvider.Gemini);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<string>();
        rig.GeminiClient.RespondImage = token => { started.SetResult(token); return late.Task; };
        using var cancel = new CancellationTokenSource();
        var check = session.CheckProviderAsync([1], cancel.Token);
        var requestToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        Assert.True(requestToken.IsCancellationRequested);
        late.SetResult("late");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.CheckProviderAsync([1], cancel.Token));
        Assert.Equal("gemini-key", Assert.Single(rig.GeminiClient.Calls).Key);
        Assert.Empty(rig.Client.Calls);
        Assert.Null(session.Result);
    }

    [Fact]
    public async Task CheckDoesNotInterruptActiveRequestOrOverwriteItsRetry()
    {
        var rig = new Harness();
        var session = rig.Create();
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        var pending = new TaskCompletionSource<string>();
        rig.Client.RespondImage = token => pending.Task.WaitAsync(token);
        var sending = session.SendAsync();
        Assert.Contains("текущего запроса", await session.CheckProviderAsync([1], default));
        Assert.Single(rig.Client.Calls);
        session.CancelAnalysis();
        await sending;
        rig.Client.RespondImage = null;
        Assert.Contains("ответ за", await session.CheckProviderAsync([1], default));
        Assert.True(session.CanRetryAnalysis);
        await session.RetryAnalysisAsync();
        Assert.Equal(3, rig.Client.Calls.Count);
        Assert.Equal(rig.Client.Calls[0], rig.Client.Calls[2]);
    }
}
