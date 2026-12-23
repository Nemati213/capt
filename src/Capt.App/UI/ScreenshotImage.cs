using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Capt.Core;

namespace Capt.App.UI;

/// <summary>
/// Shows a screenshot decoded only as large as its place on screen. A full-size copy takes up to 14 MB, and a preview
/// on another tab or in a hidden window is never laid out, so it takes nothing.
/// </summary>
internal sealed class ScreenshotImage : Image
{
    // Decode in steps, so dragging the edge of the window does not decode the JPEG again for every pixel.
    private const int Step = 256;

    public static readonly DependencyProperty ScreenshotProperty = DependencyProperty.Register(
        nameof(Screenshot), typeof(Screenshot), typeof(ScreenshotImage),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure,
                                      (image, _) => ((ScreenshotImage)image).Source = null));

    public Screenshot? Screenshot
    {
        get => (Screenshot?)GetValue(ScreenshotProperty);
        set => SetValue(ScreenshotProperty, value);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Screenshot is { } screenshot && LongSide(screenshot, constraint) is var needed and > 0 &&
            (Source as BitmapSource is not { } shown || Math.Max(shown.PixelWidth, shown.PixelHeight) < needed))
            Source = JpegImageConverter.Decode(screenshot, needed);
        return base.MeasureOverride(constraint);
    }

    /// <summary>Pixels along the longest side of the screenshot when it fills <paramref name="place"/>.</summary>
    private int LongSide(Screenshot screenshot, Size place)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var scale = Math.Min(1, Math.Min(place.Width * dpi.DpiScaleX / screenshot.Width,
                                         place.Height * dpi.DpiScaleY / screenshot.Height));
        var full = Math.Max(screenshot.Width, screenshot.Height);
        return Math.Min(full, (int)Math.Ceiling(full * scale / Step) * Step);
    }
}
