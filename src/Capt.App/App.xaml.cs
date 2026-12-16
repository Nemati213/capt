using System.Runtime.InteropServices;
using System.Windows;

namespace Capt.App;

public partial class App : Application
{
    private const string InstanceName = @"Local\local.capt.Capt.SingleInstance";
    private const string ReopenEventName = @"Local\local.capt.Capt.Reopen";
    private const int AsfwAny = -1;

    // One Capt per user session, so two copies never fight over the same hotkeys.
    private Mutex? _singleInstance;
    private EventWaitHandle? _reopenRequest;
    private RegisteredWaitHandle? _reopenWait;
    private AppController? _controller;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.FirstOrDefault() == "--speech-worker")
        {
            Shutdown(Task.Run(() => Capt.Audio.Transcription.RecognitionWorker.Run(e.Args)).GetAwaiter().GetResult());
            return;
        }
        _singleInstance = new Mutex(true, InstanceName, out var isFirst);
        _reopenRequest = new EventWaitHandle(false, EventResetMode.AutoReset, ReopenEventName);
        if (!isFirst)
        {
            // Launching Capt again shows the running copy, like reopening the app on macOS.
            // This process was just started by the user, so it may hand foreground rights to the running copy.
            AllowSetForegroundWindow(AsfwAny);
            _reopenRequest.Set();
            _reopenRequest.Dispose();
            _reopenRequest = null;
            _singleInstance.Dispose();
            _singleInstance = null;
            Shutdown();
            return;
        }

        _controller = new AppController();
        _controller.Start();
        _reopenWait = ThreadPool.RegisterWaitForSingleObject(_reopenRequest, (_, _) =>
            Dispatcher.BeginInvoke(() => _controller?.Reopen()), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _reopenWait?.Unregister(null);
        _reopenRequest?.Dispose();
        _controller?.Dispose();
        _controller = null;
        _singleInstance?.ReleaseMutex();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
