using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using Capt.Core;

namespace Capt.App.UI;

/// <summary>Decodes the in-memory JPEG for a thumbnail.</summary>
internal sealed class JpegImageConverter : IValueConverter
{
    public int DecodeSize { get; set; }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Screenshot screenshot ? Decode(screenshot, DecodeSize) : null;

    /// <param name="longSide">Longest side in pixels. Smaller screenshots keep their size.</param>
    internal static BitmapSource Decode(Screenshot screenshot, int longSide)
    {
        var image = new BitmapImage();
        image.BeginInit();
        if (Math.Max(screenshot.Width, screenshot.Height) > longSide)
        {
            if (screenshot.Width >= screenshot.Height) image.DecodePixelWidth = longSide;
            else image.DecodePixelHeight = longSide;
        }
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(screenshot.Jpeg);
        image.EndInit();
        image.Freeze();
        return image;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Visible for true, a non-null value or a non-empty string.</summary>
internal sealed class VisibleWhenConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var present = value switch
        {
            bool flag => flag,
            string text => text.Length > 0,
            null => false,
            _ => true
        };
        return present != Invert ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

internal sealed class ScreenshotSizeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Screenshot screenshot ? $"{screenshot.Width} × {screenshot.Height}" : "Весь экран или область";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
