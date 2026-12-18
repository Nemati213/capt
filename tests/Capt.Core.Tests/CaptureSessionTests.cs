using Capt.Core;

namespace Capt.Core.Tests;

public class CaptureSessionTests
{
    [Fact]
    public async Task NormalCaptureShowsWorkspaceAndDoesNotSend()
    {
        var harness = new Harness();
        var session = harness.Create();

        Assert.True(await session.CaptureAsync(selectRegion: false));
        Assert.NotNull(session.Screenshot);
        Assert.Empty(harness.Client.Calls);
        Assert.Null(session.StealthStatus);
        Assert.Null(session.Activity);
        Assert.Null(harness.Capture.Regions.Single());
    }

    [Fact]
    public async Task SendUsesActivePromptQuestionAndModel()
    {
        var harness = new Harness();
        var session = harness.Create();
        await session.LoadApiKeyIfNeededAsync();
        session.SaveSystemPrompt(new SystemPrompt { Name = " Код ", Text = " Реши задачу " });
        session.Prompt = "что тут?";
        session.Model = "  ";
        await session.CaptureAsync(false);

        await session.SendAsync();

        var call = harness.Client.Calls.Single();
        Assert.Equal(("что тут?", "Реши задачу", ChatCompletionClient.DefaultModel, "sk-test"),
                     (call.Prompt, call.System, call.Model, call.Key));
        Assert.Equal("ответ", session.Answer);
        Assert.Null(session.Activity);
    }

    [Fact]
    public async Task SendWithoutKeyDoesNothing()
    {
        var harness = new Harness { Keys = new FakeKeyStore() };
        var session = harness.Create();
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);

        Assert.False(session.CanSend);
        await session.SendAsync();
        Assert.Empty(harness.Client.Calls);
    }

    [Fact]
    public async Task CancelledSelectionClearsStealthStatus()
    {
        var harness = new Harness();
        harness.Settings.Current.StealthMode = true;
        harness.Settings.Current.ActiveProfile.AutoSendScreenshots = true;
        harness.Picker.Result = null;
        var session = harness.Create();

        Assert.False(await session.CaptureAsync(true));
        Assert.Null(session.StealthStatus);
        Assert.Null(session.Screenshot);
        Assert.Equal([true], harness.Picker.StealthCalls);
    }

    [Fact]
    public async Task StealthCaptureSendsImmediatelyAndBecomesReady()
    {
        var harness = new Harness();
        harness.Settings.Current.StealthMode = true;
        harness.Settings.Current.ActiveProfile.AutoSendScreenshots = true;
        var session = harness.Create();
        var statuses = new List<StealthStatus?>();
        session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CaptureSession.StealthStatus)) statuses.Add(session.StealthStatus);
        };

        Assert.False(await session.CaptureAsync(true));

        Assert.Single(harness.Client.Calls);
        Assert.Equal("ответ", session.Answer);
        Assert.Equal([StealthStatus.Waiting, StealthStatus.Dragging, StealthStatus.Sending, StealthStatus.Ready],
                     statuses);
    }

    [Fact]
    public async Task StealthFailureShowsFailedThenClears()
    {
        var harness = new Harness();
        harness.Settings.Current.StealthMode = true;
        harness.Settings.Current.ActiveProfile.AutoSendScreenshots = true;
        harness.Client.Respond = () => throw new ProviderException("сбой");
        var session = harness.Create(TimeSpan.FromMilliseconds(50));

        await session.CaptureAsync(false);

        Assert.Equal("сбой", session.ErrorMessage);
        Assert.Equal(StealthStatus.Failed, session.StealthStatus);
        await Task.Delay(300);
        Assert.Null(session.StealthStatus);
    }

    [Fact]
    public async Task NewCaptureCancelsPendingFailedReset()
    {
        var harness = new Harness();
        harness.Settings.Current.StealthMode = true;
        harness.Settings.Current.ActiveProfile.AutoSendScreenshots = true;
        harness.Client.Respond = () => throw new ProviderException("сбой");
        var session = harness.Create(TimeSpan.FromMilliseconds(100));
        await session.CaptureAsync(false);

        harness.Client.Respond = () => "ок";
        await session.CaptureAsync(false);
        await Task.Delay(300);

        Assert.Equal(StealthStatus.Ready, session.StealthStatus);
    }

    [Fact]
    public async Task StealthWithoutKeyFails()
    {
        var harness = new Harness { Keys = new FakeKeyStore() };
        harness.Settings.Current.StealthMode = true;
        harness.Settings.Current.ActiveProfile.AutoSendScreenshots = true;
        var session = harness.Create();

        await session.CaptureAsync(false);

        Assert.Equal("Сохраните ключ OpenRouter в настройках Capt.", session.ErrorMessage);
        Assert.Equal(StealthStatus.Failed, session.StealthStatus);
        Assert.Empty(harness.Client.Calls);
    }

    [Fact]
    public async Task StealthReportsKeyStoreError()
    {
        var harness = new Harness { Keys = new FakeKeyStore { LoadError = new KeyStoreException("нет доступа") } };
        harness.Settings.Current.StealthMode = true;
        harness.Settings.Current.ActiveProfile.AutoSendScreenshots = true;
        var session = harness.Create();

        await session.CaptureAsync(false);

        Assert.Equal("нет доступа", session.ErrorMessage);
    }

    [Fact]
    public async Task CaptureErrorIsPrefixed()
    {
        var harness = new Harness();
        harness.Capture.Error = CaptureException.DisplayUnavailable();
        var session = harness.Create();

        Assert.True(await session.CaptureAsync(false));
        Assert.Equal("Не удалось сделать снимок. Экран недоступен.", session.ErrorMessage);
    }

    [Fact]
    public async Task KeyIsLoadedOnceAndSavedTrimmed()
    {
        var harness = new Harness();
        var session = harness.Create();
        await session.LoadApiKeyIfNeededAsync();
        await session.LoadApiKeyIfNeededAsync();
        Assert.Equal(1, harness.Keys.Loads);
        Assert.False(session.CanSaveKey);

        session.DraftApiKey = "  sk-new  ";
        Assert.True(session.CanSaveKey);
        await session.SaveApiKeyAsync();

        Assert.Equal("sk-new", harness.Keys.Key);
        Assert.Equal("sk-new", session.ApiKey);
        Assert.Equal("sk-new", session.DraftApiKey);
    }

    [Fact]
    public async Task EmptyDraftDeletesKey()
    {
        var harness = new Harness();
        var session = harness.Create();
        await session.LoadApiKeyIfNeededAsync();

        session.DraftApiKey = "";
        await session.SaveApiKeyAsync();

        Assert.Equal("", harness.Keys.Key);
        Assert.False(session.HasKey);
    }

    [Fact]
    public void StealthTogglePersistsAndClearsStatus()
    {
        var harness = new Harness();
        var session = harness.Create();

        session.ToggleStealth();

        Assert.True(session.IsStealthEnabled);
        Assert.False(session.AutoSendScreenshots);
        Assert.True(harness.Settings.Current.StealthMode);
        Assert.Null(session.StealthStatus);
    }

    [Fact]
    public void SystemPromptsAddEditSelectDelete()
    {
        var harness = new Harness();
        var session = harness.Create();

        session.SaveSystemPrompt(new SystemPrompt { Name = "", Text = "x" });
        Assert.Empty(session.SystemPrompts);

        var first = new SystemPrompt { Name = "A", Text = "a" };
        var second = new SystemPrompt { Name = "B", Text = "b" };
        session.SaveSystemPrompt(first);
        session.SaveSystemPrompt(second);
        Assert.Equal(second.Id, session.ActiveSystemPrompt?.Id);

        session.SaveSystemPrompt(new SystemPrompt { Id = first.Id, Name = "A2", Text = "a2" });
        Assert.Equal(["A2", "B"], session.SystemPrompts.Select(prompt => prompt.Name));
        Assert.Equal(first.Id, session.ActiveSystemPrompt?.Id);

        session.SelectSystemPrompt(null);
        Assert.Null(session.ActiveSystemPrompt);

        session.SelectSystemPrompt(second.Id);
        session.DeleteSystemPrompt(second.Id);
        Assert.Null(session.ActiveSystemPrompt);
        Assert.Single(session.SystemPrompts);
    }

    [Fact]
    public void ModelIsPersisted()
    {
        var harness = new Harness();
        var session = harness.Create();
        Assert.Equal(ChatCompletionClient.DefaultModel, session.Model);

        session.Model = "openai/gpt-5";

        Assert.Equal("openai/gpt-5", harness.Settings.Current.OpenRouterModel);
    }

    [Fact]
    public async Task GeminiAutoSendUsesSelectedModelAndRestoresAfterRestart()
    {
        var harness = new Harness();
        var session = harness.Create();
        await session.SelectProviderAsync(ApiProvider.Gemini);
        session.DraftApiKey = "gemini-test";
        await session.SaveApiKeyAsync();
        session.Model = "gemini-test-model";
        session.SaveSystemPrompt(new SystemPrompt { Name = "Кратко", Text = "Одно слово" });
        Assert.True(CaptAction.ToggleStealth.IsEnabled(session));
        session.ToggleStealth();
        harness.Settings.Current.ActiveProfile.AutoSendScreenshots = true;

        var reopened = harness.Create();
        Assert.True(reopened.IsStealthEnabled);
        reopened.Prompt = "Цвет?";
        await reopened.CaptureAsync(true);
        Assert.Equal([true], harness.Picker.StealthCalls);
        Assert.Equal(("Цвет?", "Одно слово", "gemini-test-model", "gemini-test"), Assert.Single(harness.GeminiClient.Calls));
        Assert.Equal("ответ", reopened.ResultText);
        harness.Picker.Result = null;
        Assert.False(await reopened.CaptureAsync(true));
        Assert.Single(harness.GeminiClient.Calls);
        await reopened.CaptureAsync(false);
        Assert.Equal(2, harness.GeminiClient.Calls.Count);
        reopened.ToggleStealth();
        harness.Settings.Current.ActiveProfile.AutoSendScreenshots = false;
        Assert.False(harness.Create().IsStealthEnabled);
        Assert.True(await reopened.CaptureAsync(false));
        Assert.Equal(2, harness.GeminiClient.Calls.Count);
        Assert.Empty(harness.Client.Calls);
    }

    [Fact]
    public async Task GeminiAutoSendWithoutKeyIdentifiesProvider()
    {
        var harness = new Harness();
        var session = harness.Create();
        await session.SelectProviderAsync(ApiProvider.Gemini);
        session.ToggleStealth();
        harness.Settings.Current.ActiveProfile.AutoSendScreenshots = true;
        await session.CaptureAsync(false);
        Assert.Equal("Сохраните ключ Gemini в настройках Capt.", session.ResultText);
        Assert.Empty(harness.GeminiClient.Calls);
        Assert.Empty(harness.Client.Calls);
    }

    [Fact]
    public async Task SwitchingProvidersKeepsKeysAndModelsSeparateAcrossSessions()
    {
        var harness = new Harness();
        var session = harness.Create();
        session.Model = "router-model";
        await session.LoadApiKeyIfNeededAsync();
        await session.CaptureAsync(false);
        await session.SelectProviderAsync(ApiProvider.Gemini);
        Assert.Empty(session.DraftApiKey);
        Assert.False(session.CanSend);
        Assert.Equal(ChatCompletionClient.GeminiDefaultModel, session.Model);

        session.DraftApiKey = "gemini-test";
        await session.SaveApiKeyAsync();
        session.Model = "gemini-test-model";
        session.Prompt = "Что на снимке?";
        session.SaveSystemPrompt(new SystemPrompt { Name = "Кратко", Text = "Одно слово" });
        await session.SendAsync();
        Assert.Equal((session.Prompt, "Одно слово", session.Model, "gemini-test"), Assert.Single(harness.GeminiClient.Calls));
        Assert.Empty(harness.Client.Calls);

        var reopened = harness.Create();
        await reopened.LoadApiKeyIfNeededAsync();
        Assert.Equal(ApiProvider.Gemini, reopened.Provider);
        Assert.Equal("gemini-test-model", reopened.Model);
        Assert.Equal("gemini-test", reopened.ApiKey);
        reopened.DraftApiKey = "";
        await reopened.SaveApiKeyAsync();
        Assert.Empty(harness.GeminiKeys.Key);
        await reopened.SelectProviderAsync(ApiProvider.OpenRouter);
        Assert.Equal("router-model", reopened.Model);
        Assert.Equal("sk-test", reopened.ApiKey);
        await reopened.CaptureAsync(false);
        await reopened.SendAsync();
        Assert.Equal("sk-test", Assert.Single(harness.Client.Calls).Key);
    }
}
