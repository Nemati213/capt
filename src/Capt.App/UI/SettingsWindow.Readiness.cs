using System.Windows;
using Capt.App.Audio;
using Capt.Core;

namespace Capt.App.UI;

internal partial class SettingsWindow
{
    private readonly GlobalShortcuts _shortcuts;
    private CancellationTokenSource? _check;

    private void StopCheck()
    {
        _check?.Cancel();
        CheckReport.Text = "";
    }

    private string CheckKeys()
    {
        var map = _settings.Current.Shortcuts;
        if (!map.Enabled) return "Глобальные сочетания выключены. Проверьте вкладку «Горячие клавиши».";
        var keys = ShortcutCommand.All.Select(map.Active).OfType<Hotkey>().Distinct().ToList();
        var busy = keys.Where(key => !_shortcuts.CanRegister(key)).ToList();
        return busy.Count == 0 ? $"Клавиши · доступны все назначенные сочетания ({keys.Count})."
            : $"Клавиши · {string.Join(", ", busy)} уже заняты. Проверьте вкладку «Горячие клавиши».";
    }

    private static byte[] TestPicture()
    {
        using var image = new System.Drawing.Bitmap(96, 96);
        using (var graphics = System.Drawing.Graphics.FromImage(image))
            graphics.Clear(System.Drawing.Color.DodgerBlue);
        using var bytes = new System.IO.MemoryStream();
        image.Save(bytes, System.Drawing.Imaging.ImageFormat.Jpeg);
        return bytes.ToArray();
    }

    private async Task<string> CheckSpeechAsync(CancellationToken cancellation)
    {
        const string skipped = "Речь · пропущено из-за записи или обработки.";
        if (_recording.Phase != RecordingPhase.Idle) return skipped;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        // Closing the worker pipes can wait for process exit. Keep it off the UI thread.
        using var registration = cancellation.Register(() => _ = limit.CancelAsync());
        void OnRecordingChanged()
        {
            if (_recording.Phase != RecordingPhase.Idle) _ = limit.CancelAsync();
        }

        _recording.Changed += OnRecordingChanged;
        try
        {
            var backend = await Task.Run(() => SpeechRecording.ProbeAsync(limit.Token), limit.Token);
            limit.Token.ThrowIfCancellationRequested();
            return $"Речь · Silero и {backend} обработали тестовую тишину.";
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException)
        {
            return _recording.Phase != RecordingPhase.Idle ? skipped : "Речь · превышено время проверки.";
        }
        catch (System.IO.FileNotFoundException)
        {
            return "Речь · не найдены модели. Проверьте папку models рядом с Capt.exe.";
        }
        catch (Exception)
        {
            return "Речь · сбой распознавания. Проверьте модели и перезапустите Capt.";
        }
        finally { _recording.Changed -= OnRecordingChanged; }
    }

    private async void OnCheck(object sender, RoutedEventArgs args)
    {
        if (_check is not null) { StopCheck(); return; }
        using var check = new CancellationTokenSource();
        _check = check;
        var cloud = sender == CloudCheckButton;
        var active = cloud ? CloudCheckButton : CheckButton;
        var other = cloud ? CheckButton : CloudCheckButton;
        var caption = active.Content;
        active.Content = "Отменить";
        other.IsEnabled = false;
        try
        {
            var keys = CheckKeys();
            var progress = cloud ? "Проверяю ключ и модель…" : "Проверяю наличие ключа…";
            CheckReport.Text = $"\n{keys}\n{progress}";
            var api = await _session.CheckProviderAsync(cloud ? TestPicture() : null, check.Token);
            if (check.IsCancellationRequested) return;
            CheckReport.Text = $"\n{keys}\n{api}\nПроверяю распознавание…";
            var speech = await CheckSpeechAsync(check.Token);
            if (!check.IsCancellationRequested) CheckReport.Text = $"\n{keys}\n{api}\n{speech}";
        }
        catch (Exception)
        {
            if (!check.IsCancellationRequested) CheckReport.Text = "\nНе удалось выполнить проверку. Повторите попытку.";
        }
        finally
        {
            _check = null;
            active.Content = caption;
            other.IsEnabled = true;
        }
    }
}
