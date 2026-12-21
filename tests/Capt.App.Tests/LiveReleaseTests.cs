using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Capt.App.Audio;
using Capt.App.Platform;
using Capt.App.UI;
using Capt.Core;
using Xunit.Abstractions;

namespace Capt.App.Tests;

// Explicitly opt in to three paid completions. All data is synthetic, including the images.
// The rate limit is local so the main request cannot incur an extra charge.
public class LiveReleaseTests(ITestOutputHelper output)
{
    private sealed class ReleaseTransport() : DelegatingHandler(new SocketsHttpHandler
        { UseCookies = false, AllowAutoRedirect = false })
    {
        public int Posts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Post)
            {
                if (++Posts == 2)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                        { Content = new StringContent("{}") });
                if (Posts > 4) throw new InvalidOperationException("Unexpected extra completion.");
            }
            return base.SendAsync(request, token);
        }
    }

    [Fact]
    public Task CheckThenFallbackThenFollowUp() => UiThread.Run(async () =>
    {
        if (Environment.GetEnvironmentVariable("CAPT_LIVE_RELEASE") != "1") return;
        var main = Environment.GetEnvironmentVariable("CAPT_LIVE_MODEL");
        var fallback = Environment.GetEnvironmentVariable("CAPT_LIVE_FALLBACK");
        Assert.False(string.IsNullOrWhiteSpace(main) || string.IsNullOrWhiteSpace(fallback) || main == fallback);
        WindowRenderTests.EnsureAppResources();
        using var transport = new ReleaseTransport();
        var settings = new MemorySettingsStore(new AppSettings
        {
            Provider = ApiProvider.OpenRouter, OpenRouterModel = main, OpenRouterFallbackModel = fallback,
            AnswerLength = AnswerLength.Short
        });
        var session = new CaptureSession(settings, new(new CredentialKeyStore(), new ChatCompletionClient(transport)),
            new(new WindowRenderTests.FakeKeys(), new WindowRenderTests.FakeClient()),
            new WindowRenderTests.FakeCapture(), new WindowRenderTests.NoPicker());
        var recording = new RecordingSession(settings: settings);
        using var router = new OutputRouter(session, recording, settings);
        using var analysis = new RecordingAnalysis(session, recording, () => { });
        using var keys = new Win32Hotkeys();
        var window = new SettingsWindow(session, settings, recording, new GlobalShortcuts(keys))
            { ShowActivated = false, Left = -20000, WindowStartupLocation = WindowStartupLocation.Manual };
        var picker = new QuickPickWindow();
        var previous = CaptWindow.IsQuitting;
        try
        {
            await session.LoadApiKeyIfNeededAsync();
            Assert.True(session.HasKey, "OpenRouter credential unavailable.");
            Assert.True(WindowPrivacy.Current.TryShow(window));
            window.CloudCheckButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 950 && !window.CheckButton.IsEnabled; i++) await Task.Delay(100);
            var report = window.CheckReport.Text;
            output.WriteLine(report);
            Assert.True(window.CheckButton.IsEnabled);
            Assert.Contains("ответ за", report);
            Assert.Contains("Silero", report);
            Assert.Null(session.Result);
            window.Hide();

            session.Prompt = "Опиши цвета градиента на тестовой картинке в двух коротких предложениях.";
            await session.CaptureAsync(false);
            await session.FlushAsync(session.ManualTarget, () => { });
            Assert.Equal(2, transport.Posts);
            Assert.True(analysis.CanRetryWithFallback);
            await analysis.RetryWithFallbackAsync(_ => false);
            Assert.Equal(2, transport.Posts);
            await session.CaptureAsync(false);
            var fresh = session.Screenshot;
            session.ToggleStealth();
            await analysis.RetryWithFallbackAsync(offer => offer.Images == 1 && offer.Texts == 0 &&
                offer.OriginalModel == main && offer.Model == fallback);
            Assert.True(session.Result is { IsPartial: false }, "Fallback did not complete.");
            Assert.Equal(fallback, session.Result.Model);
            Assert.Equal(main, session.Model);
            Assert.False(router.IsAnswerShown);
            Assert.Equal(3, transport.Posts);
            output.WriteLine($"Fallback {fallback} · {session.Answer?.Length} characters · {session.Result.End}");

            var menu = Assert.IsType<FollowUpMenu>(session.GetFollowUpMenu());
            Task? followUp = null;
            picker.Load(CaptAction.PickFollowUp, () => AppController.FollowUpChoices(session, menu,
                command => followUp = session.FollowUpAsync(menu.Id, command)));
            Assert.True(picker.Choose(0));
            Assert.NotNull(followUp);
            await followUp;
            Assert.Equal(4, transport.Posts);
            Assert.True(session.Result is { IsPartial: false }, "Follow-up did not complete.");
            Assert.Equal(fallback, session.Result.Model);
            Assert.Same(fresh, Assert.Single(session.Buffer.Screenshots));
            Assert.Equal(2, router.AnswerCount);
            Assert.False(router.IsAnswerShown);
            output.WriteLine($"Follow-up · {session.Answer?.Length} characters · {session.Result.End}");
            session.ResetFollowUp();
            Assert.False(session.CanFollowUp);
            Assert.Equal(2, router.AnswerCount);
        }
        finally
        {
            CaptWindow.IsQuitting = true;
            picker.Close();
            window.Close();
            CaptWindow.IsQuitting = previous;
        }
    });
}
