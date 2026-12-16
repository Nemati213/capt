using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Capt.App.Platform;
using Capt.Core;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinRT;

namespace Capt.App.Tests;

internal static class GraphicsCaptureProbe
{
    public static async Task<byte[]> SampleAsync(PixelRect area)
    {
        if (!GraphicsCaptureSession.IsSupported())
            throw new NotSupportedException("Windows.Graphics.Capture is unavailable on this desktop.");

        var monitor = Native.MonitorFromPoint(new Native.Point { X = area.X, Y = area.Y }, 0);
        var info = new Native.MonitorInfoEx { Size = Marshal.SizeOf<Native.MonitorInfoEx>() };
        if (monitor == 0 || !Native.GetMonitorInfo(monitor, ref info))
            throw new InvalidOperationException("Cannot locate the display containing the test window.");

        var item = CreateMonitorItem(monitor);
        using var device = CreateHardwareDevice();
        using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device,
            DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, item.Size);
        using var session = pool.CreateCaptureSession(item);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.FrameArrived += (_, _) => ready.TrySetResult();
        session.IsCursorCaptureEnabled = false;
        session.StartCapture();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var frame = pool.TryGetNextFrame() ?? throw new InvalidOperationException("No WGC frame.");
        using var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface);
        var bytes = new byte[checked(bitmap.PixelWidth * bitmap.PixelHeight * 4)];
        bitmap.CopyToBuffer(bytes.AsBuffer());

        var sample = new byte[area.Width * area.Height * 4];
        for (var row = 0; row < area.Height; row++)
        {
            var offset = (area.Y - info.Monitor.Top + row) * bitmap.PixelWidth + area.X - info.Monitor.Left;
            Buffer.BlockCopy(bytes, offset * 4, sample, row * area.Width * 4, area.Width * 4);
        }
        return sample;
    }

    private static GraphicsCaptureItem CreateMonitorItem(nint monitor)
    {
        var factory = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var item = factory.CreateForMonitor(monitor, new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760"));
        try { return GraphicsCaptureItem.FromAbi(item); }
        finally { Marshal.Release(item); }
    }

    private static IDirect3DDevice CreateHardwareDevice()
    {
        const uint hardware = 1, bgraSupport = 0x20, sdkVersion = 7;
        Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, hardware, 0, bgraSupport, 0, 0, sdkVersion,
            out var d3d, out _, 0));
        nint dxgi = 0, inspectable = 0;
        try
        {
            var iid = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C"); // IDXGIDevice
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(d3d, in iid, out dxgi));
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out inspectable));
            return MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
        }
        finally
        {
            if (inspectable != 0) Marshal.Release(inspectable);
            if (dxgi != 0) Marshal.Release(dxgi);
            Marshal.Release(d3d);
        }
    }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint window, in Guid iid);
        nint CreateForMonitor(nint monitor, in Guid iid);
    }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, uint driverType, nint software, uint flags,
        nint featureLevels, uint featureLevelsCount, uint sdkVersion, out nint device, out uint featureLevel,
        nint immediateContext);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint device);
}
