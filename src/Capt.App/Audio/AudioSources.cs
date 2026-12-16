using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Capt.App.Audio;

internal sealed class SourceUnavailableException(string name)
    : InvalidOperationException($"Процесс {name} больше недоступен.");

internal sealed record AudioSource(int Pid, DateTime ProcessStart, string ProcessName)
{
    public string Title => $"{ProcessName} · PID {Pid}";
    internal List<AudioSessionControl> Sessions { get; } = [];

    public bool Matches(string? name) => string.Equals(ProcessName, name, StringComparison.OrdinalIgnoreCase);

    public bool SameProcess(AudioSource other) =>
        Pid == other.Pid && ProcessStart == other.ProcessStart && Matches(other.ProcessName);

    // The target may have exited or its PID may have been reused while Whisper was loading.
    public Process OpenTarget()
    {
        Process? target = null;
        try
        {
            target = Process.GetProcessById(Pid);
            if (!target.HasExited && target.StartTime == ProcessStart && Matches(target.ProcessName)) return target;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or
                                       System.ComponentModel.Win32Exception) { }
        target?.Dispose();
        throw new SourceUnavailableException(ProcessName);
    }

    public float? ReadVolume()
    {
        float? volume = null;
        foreach (var session in Sessions)
        {
            try
            {
                var control = session.SimpleAudioVolume;
                volume = Math.Max(volume ?? 0, control.Mute ? 0 : control.Volume);
            }
            catch (COMException) { /* Session ended. */ }
        }
        return volume;
    }
}

internal sealed class AudioSources : IDisposable
{
    private readonly List<AudioSource> _sources = [];

    public IReadOnlyList<AudioSource> Refresh()
    {
        Dispose();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var endpoint in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using var device = endpoint;
                var manager = device.AudioSessionManager;
                manager.RefreshSessions();
                var sessions = manager.Sessions;
                if (sessions is null) continue;
                for (var i = 0; i < sessions.Count; i++)
                {
                    var session = sessions[i];
                    try
                    {
                        var pid = (int)session.GetProcessID;
                        if (pid <= 0 || pid == Environment.ProcessId || session.IsSystemSoundsSession ||
                            session.State == AudioSessionState.AudioSessionStateExpired) continue;
                        var source = _sources.Find(item => item.Pid == pid);
                        if (source is null)
                        {
                            using var process = Process.GetProcessById(pid);
                            source = new AudioSource(pid, process.StartTime, process.ProcessName);
                            _sources.Add(source);
                        }
                        source.Sessions.Add(session);
                        session = null;
                    }
                    catch (Exception error) when (error is ArgumentException or InvalidOperationException or
                                                   System.ComponentModel.Win32Exception or COMException)
                    {
                        // Audio sessions can disappear during enumeration.
                    }
                    finally { session?.Dispose(); }
                }
            }
        }
        catch (COMException) { /* Process loopback can work even when the mixer is unavailable. */ }
        var useProcesses = _sources.Count == 0;
        if (useProcesses) AddProcesses();
        return _sources.OrderBy(item => item.Title).ToArray();
    }

    private void AddProcesses()
    {
        using var self = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id != self.Id && process.SessionId == self.SessionId)
                        _sources.Add(new AudioSource(process.Id, process.StartTime, process.ProcessName));
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Process exited or belongs to a protected application.
                }
            }
        }
    }

    public void Dispose()
    {
        foreach (var source in _sources)
            foreach (var session in source.Sessions) session.Dispose();
        _sources.Clear();
    }
}
