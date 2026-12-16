using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.Capture;

/// <summary>
/// Copies screen pixels with GDI. Capt's windows are cloaked for the copy, so they never reach the image.
/// Call from the UI thread.
/// </summary>
internal sealed class GdiScreenCapture : IScreenCapture
{
    private const int JpegQuality = 90;

    public async Task<Screenshot> TakeScreenshotAsync(CaptureRegion? region)
    {
        var source = CaptureGeometry.ResolveSource(region, Monitors.All());
        var (width, height) = CaptureGeometry.ScaleToFit(source.Width, source.Height,
                                                         CaptureGeometry.MaxScreenshotDimension);
        var pixels = CapturePixels(source, width, height);
        var jpeg = await Task.Run(() => EncodeJpeg(pixels, width, height));
        return new Screenshot(jpeg, width, height);
    }

    /// <summary>
    /// BGRA pixels of <paramref name="area"/> squeezed into <paramref name="width"/>×<paramref name="height"/>,
    /// for picking the answer line's colours. Used locally only, never sent anywhere.
    /// </summary>
    public static byte[] SampleBackground(PixelRect area, int width, int height) => CapturePixels(area, width, height);

    /// <summary>Returns top-down BGRA rows scaled to <paramref name="width"/>×<paramref name="height"/>.</summary>
    private static byte[] CapturePixels(PixelRect source, int width, int height)
    {
        using var hidden = OwnWindows.Hide();
        hidden.WaitForComposition();

        var screen = Native.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) throw CaptureException.DisplayUnavailable();
        var memory = IntPtr.Zero;
        var bitmap = IntPtr.Zero;
        var previous = IntPtr.Zero;
        try
        {
            memory = Native.CreateCompatibleDC(screen);
            var header = new Native.BitmapInfoHeader
            {
                Size = Marshal.SizeOf<Native.BitmapInfoHeader>(),
                Width = width,
                Height = -height, // Negative height gives top-down rows.
                Planes = 1,
                BitCount = 32
            };
            bitmap = Native.CreateDIBSection(memory, ref header, Native.DibRgbColors, out var bits, IntPtr.Zero, 0);
            if (memory == IntPtr.Zero || bitmap == IntPtr.Zero) throw CaptureException.EncodingFailed();
            previous = Native.SelectObject(memory, bitmap);

            // CaptureBlt includes layered windows of other apps, such as translucent overlays.
            var operation = Native.SrcCopy | Native.CaptureBlt;
            bool copied;
            if (width == source.Width && height == source.Height)
            {
                copied = Native.BitBlt(memory, 0, 0, width, height, screen, source.X, source.Y, operation);
            }
            else
            {
                Native.SetStretchBltMode(memory, Native.Halftone);
                Native.SetBrushOrgEx(memory, 0, 0, IntPtr.Zero);
                copied = Native.StretchBlt(memory, 0, 0, width, height, screen, source.X, source.Y,
                                           source.Width, source.Height, operation);
            }
            if (!copied) throw CaptureException.DisplayUnavailable();
            Native.GdiFlush();

            var pixels = new byte[width * height * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return pixels;
        }
        finally
        {
            if (previous != IntPtr.Zero) Native.SelectObject(memory, previous);
            if (bitmap != IntPtr.Zero) Native.DeleteObject(bitmap);
            if (memory != IntPtr.Zero) Native.DeleteDC(memory);
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private static byte[] EncodeJpeg(byte[] pixels, int width, int height)
    {
        try
        {
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
            var encoder = new JpegBitmapEncoder { QualityLevel = JpegQuality };
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return stream.ToArray();
        }
        catch (Exception error) when (error is not CaptureException)
        {
            throw CaptureException.EncodingFailed();
        }
    }
}
