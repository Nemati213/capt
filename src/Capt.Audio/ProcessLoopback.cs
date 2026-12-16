using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Capt.Audio;

/// <summary>
/// Records the audio of one process tree (or everything except one process tree) into a WAV file,
/// using WASAPI process loopback (Windows 10 2004+, ActivateAudioInterfaceAsync with "VAD\Process_Loopback").
/// </summary>
public sealed class ProcessAudioRecorder : IDisposable
{
    // 32-bit float: the audio engine mixes in float, so a quiet per-app volume slider loses no precision
    // and can be undone exactly by Gain. 16-bit would throw away low bits at low slider positions.
    public static readonly WaveFormat Format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

    /// <summary>Largest gain used to undo a quiet slider (1% volume). Below that the signal is treated as muted.</summary>
    public const float MaxGain = 100f;

    private readonly IAudioClient _client;
    private readonly IAudioCaptureClient _capture;
    private readonly AutoResetEvent _packetReady = new(false);
    private readonly WaveFileWriter _writer;
    private readonly Thread _thread;
    private volatile bool _stopping;
    private volatile float _gain = 1f;
    private long _framesWritten;
    private float _peak;

    private ProcessAudioRecorder(IAudioClient client, string path)
    {
        _client = client;
        Path = path;
        _client.SetEventHandle(_packetReady.SafeWaitHandle.DangerousGetHandle());
        var iid = typeof(IAudioCaptureClient).GUID;
        _capture = (IAudioCaptureClient)_client.GetService(ref iid);
        _writer = new WaveFileWriter(path, Format);
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "Loopback " + System.IO.Path.GetFileName(path) };
    }

    public string Path { get; }
    public Exception? Error { get; private set; }
    public TimeSpan Recorded => TimeSpan.FromSeconds((double)Interlocked.Read(ref _framesWritten) / Format.SampleRate);

    /// <summary>
    /// Multiplier applied to captured samples. Process loopback taps the app's audio after its per-app
    /// volume slider (Volume mixer) but before the master volume, so setting Gain = 1 / slider restores full level.
    /// </summary>
    public float Gain { get => _gain; set => _gain = Math.Clamp(value, 0f, MaxGain); }

    /// <summary>Peak level since the previous call, after Gain; 1 = full scale.</summary>
    public double TakePeak() => Interlocked.Exchange(ref _peak, 0f);

    /// <summary>
    /// Receives every block written to the file (interleaved stereo float at <see cref="Format"/>, after Gain,
    /// including silence padding) on the capture thread. Must return quickly; copy the data if it is kept.
    /// </summary>
    public delegate void SamplesHandler(ReadOnlySpan<float> interleaved);

    private SamplesHandler? _onSamples;

    /// <param name="processId">Target process; its child processes are included too.</param>
    /// <param name="excludeTarget">True records everything except that process tree.</param>
    /// <param name="onSamples">Optional tap on the recorded audio, attached before capture starts.</param>
    public static Task<ProcessAudioRecorder> StartAsync(int processId, bool excludeTarget, string path,
                                                        SamplesHandler? onSamples = null) =>
        // The process loopback client cannot be marshalled between COM apartments, so every call on it
        // (activation, setup, capture, stop, release) stays on MTA threads, never on the WPF (STA) thread.
        Task.Run(() => StartInMtaAsync(processId, excludeTarget, path, onSamples));

    private static async Task<ProcessAudioRecorder> StartInMtaAsync(int processId, bool excludeTarget, string path,
                                                                    SamplesHandler? onSamples)
    {
        var client = await ActivateAsync(processId, excludeTarget).ConfigureAwait(false);
        try
        {
            var format = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormat>());
            try
            {
                Marshal.StructureToPtr(Format, format, false);
                const uint flags = Native.StreamFlagsLoopback | Native.StreamFlagsEventCallback |
                                   Native.StreamFlagsAutoConvertPcm | Native.StreamFlagsSrcDefaultQuality;
                client.Initialize(0 /* shared */, flags, 2_000_000 /* 200 ms */, 0, format, IntPtr.Zero);
            }
            finally
            {
                Marshal.FreeHGlobal(format);
            }
            var recorder = new ProcessAudioRecorder(client, path) { _onSamples = onSamples };
            client.Start();
            recorder._thread.Start();
            return recorder;
        }
        catch
        {
            Marshal.ReleaseComObject(client);
            throw;
        }
    }

    public void Stop()
    {
        if (_stopping) return;
        _stopping = true;
        _packetReady.Set();
        _thread.Join(); // the capture thread stops and releases the COM objects itself
        _writer.Dispose();
    }

    public void Dispose()
    {
        Stop();
        _packetReady.Dispose();
    }

    private void CaptureLoop()
    {
        var buffer = new byte[Format.AverageBytesPerSecond];
        var clock = Stopwatch.StartNew();
        try
        {
            while (!_stopping)
            {
                _packetReady.WaitOne(100);
                var received = false;
                while (!_stopping)
                {
                    _capture.GetNextPacketSize(out var packet);
                    if (packet == 0) break;
                    _capture.GetBuffer(out var data, out var frames, out var flags, out _, out _);
                    var bytes = (int)frames * Format.BlockAlign;
                    if (buffer.Length < bytes) buffer = new byte[bytes];
                    if ((flags & Native.BufferFlagsSilent) != 0) Array.Clear(buffer, 0, bytes);
                    else Marshal.Copy(data, buffer, 0, bytes);
                    _capture.ReleaseBuffer(frames);
                    Append(buffer, bytes);
                    received = true;
                }
                // If the stream delivers nothing while the app is quiet, fill the gap with silence
                // so the file timeline matches wall-clock time. 200 ms slack covers normal latency.
                if (!received) PadSilence(clock.Elapsed.TotalSeconds * Format.SampleRate - Format.SampleRate / 5.0);
            }
        }
        catch (Exception error)
        {
            Error = error;
        }
        finally
        {
            try { _client.Stop(); } catch (Exception) { }
            Marshal.ReleaseComObject(_capture);
            Marshal.ReleaseComObject(_client);
        }
    }

    private void Append(byte[] buffer, int bytes)
    {
        var samples = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, bytes));
        var gain = _gain;
        var peak = 0f;
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] *= gain;
            peak = Math.Max(peak, Math.Abs(samples[i]));
        }
        _writer.Write(buffer, 0, bytes);
        Interlocked.Add(ref _framesWritten, bytes / Format.BlockAlign);
        if (peak > Volatile.Read(ref _peak)) Volatile.Write(ref _peak, peak);
        Tap(samples);
    }

    private void PadSilence(double targetFrames)
    {
        var missing = (long)targetFrames - Interlocked.Read(ref _framesWritten);
        if (missing <= 0) return;
        var silence = new byte[missing * Format.BlockAlign];
        _writer.Write(silence, 0, silence.Length);
        Interlocked.Add(ref _framesWritten, missing);
        Tap(MemoryMarshal.Cast<byte, float>(silence.AsSpan()));
    }

    /// <summary>A failing tap stops feeding the tap, never the recording.</summary>
    public Exception? TapError { get; private set; }

    private void Tap(ReadOnlySpan<float> samples)
    {
        if (_onSamples is null || TapError is not null) return;
        try { _onSamples(samples); }
        catch (Exception error) { TapError = error; }
    }

    /// <summary>
    /// Writes a 16 kHz mono 16-bit copy next to the recording (input format for speech recognizers),
    /// normalized so its loudest peak sits at -1 dBFS whatever the playback level was.
    /// </summary>
    public static string WriteSpeechCopy(string path)
    {
        var target = System.IO.Path.ChangeExtension(path, null) + "_16k.wav";
        float peak;
        using (var reader = new WaveFileReader(path))
            peak = Peak(Speech(reader));
        using (var reader = new WaveFileReader(path))
        {
            var gain = peak > 1e-4f ? 0.89f / peak : 1f; // 0.89 ≈ -1 dBFS
            WaveFileWriter.CreateWaveFile16(target, new VolumeSampleProvider(Speech(reader)) { Volume = gain });
        }
        return target;

        static ISampleProvider Speech(WaveFileReader reader) => new WdlResamplingSampleProvider(
            new StereoToMonoSampleProvider(reader.ToSampleProvider()) { LeftVolume = 0.5f, RightVolume = 0.5f }, 16000);

        static float Peak(ISampleProvider source)
        {
            var buffer = new float[16000];
            var peak = 0f;
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                for (var i = 0; i < read; i++) peak = Math.Max(peak, Math.Abs(buffer[i]));
            return peak;
        }
    }

    private static async Task<IAudioClient> ActivateAsync(int processId, bool excludeTarget)
    {
        // AUDIOCLIENT_ACTIVATION_PARAMS { ActivationType, TargetProcessId, ProcessLoopbackMode } in a VT_BLOB PROPVARIANT.
        var parameters = Marshal.AllocHGlobal(12);
        var variant = Marshal.AllocHGlobal(Native.PropVariantSize);
        try
        {
            Marshal.WriteInt32(parameters, 0, 1); // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            Marshal.WriteInt32(parameters, 4, processId);
            Marshal.WriteInt32(parameters, 8, excludeTarget ? 1 : 0); // EXCLUDE / INCLUDE_TARGET_PROCESS_TREE
            for (var i = 0; i < Native.PropVariantSize; i++) Marshal.WriteByte(variant, i, 0);
            Marshal.WriteInt16(variant, 0, 65); // VT_BLOB
            Marshal.WriteInt32(variant, 8, 12); // blob.cbSize
            Marshal.WriteIntPtr(variant, 8 + IntPtr.Size, parameters); // blob.pBlobData

            var handler = new ActivationHandler();
            Native.ActivateAudioInterfaceAsync(Native.VirtualProcessLoopback, typeof(IAudioClient).GUID, variant,
                                               handler, out var operation);
            try
            {
                return await handler.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                GC.KeepAlive(handler);
                Marshal.ReleaseComObject(operation);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(variant);
            Marshal.FreeHGlobal(parameters);
        }
    }

    private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public TaskCompletionSource<IAudioClient> Completed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try
            {
                operation.GetActivateResult(out var hr, out var result);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);
                Completed.TrySetResult((IAudioClient)result);
            }
            catch (Exception error)
            {
                Completed.TrySetException(error);
            }
        }
    }
}

internal static class Native
{
    public const string VirtualProcessLoopback = @"VAD\Process_Loopback";
    public const uint StreamFlagsLoopback = 0x00020000;
    public const uint StreamFlagsEventCallback = 0x00040000;
    public const uint StreamFlagsSrcDefaultQuality = 0x08000000;
    public const uint StreamFlagsAutoConvertPcm = 0x80000000;
    public const uint BufferFlagsSilent = 0x2;
    public static readonly int PropVariantSize = 8 + 2 * IntPtr.Size;

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation operation);
}

[ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    void Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
    uint GetBufferSize();
    long GetStreamLatency();
    uint GetCurrentPadding();
    [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
    IntPtr GetMixFormat();
    void GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
    void Start();
    void Stop();
    void Reset();
    void SetEventHandle(IntPtr eventHandle);
    [return: MarshalAs(UnmanagedType.IUnknown)] object GetService(ref Guid interfaceId);
}

[ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClient
{
    void GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
    void ReleaseBuffer(uint frames);
    void GetNextPacketSize(out uint frames);
}

[ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceAsyncOperation
{
    void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
}

[ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceCompletionHandler
{
    void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
}

/// <summary>Marker that lets the completion handler be called from any thread.</summary>
[ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAgileObject { }
