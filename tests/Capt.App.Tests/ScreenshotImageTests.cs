using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Capt.App.UI;
using Capt.Core;

namespace Capt.App.Tests;

public class ScreenshotImageTests
{
    [Fact]
    public Task DecodesOnlyWhatFitsAndGrowsWithTheWindow() => UiThread.Run(() =>
    {
        var image = new ScreenshotImage { Screenshot = Shot(2400, 1500) };
        Assert.Null(image.Source); // Nothing is decoded until the preview has a place on screen.

        var small = Lay(image, 300, 300);
        Assert.InRange(small.PixelWidth, 300, 1200);
        Assert.Equal(300, image.DesiredSize.Width, 1); // Still fills its place like a full-size copy.
        Assert.Same(small, Lay(image, 290, 290));

        var large = Lay(image, 5000, 5000);
        Assert.Equal(2400, large.PixelWidth); // Never larger than the screenshot itself.
        Assert.Same(large, Lay(image, 300, 300));

        image.Screenshot = Shot(100, 60);
        Assert.Null(image.Source);
        Assert.Equal(100, Lay(image, 300, 300).PixelWidth);
        image.Screenshot = null;
        Assert.Null(image.Source);
        return Task.CompletedTask;
    });

    private static BitmapSource Lay(ScreenshotImage image, double width, double height)
    {
        image.Measure(new Size(width, height));
        image.Arrange(new Rect(0, 0, width, height));
        return Assert.IsAssignableFrom<BitmapSource>(image.Source);
    }

    private static Screenshot Shot(int width, int height)
    {
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null,
                                                                  new byte[width * height * 4], width * 4)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return new Screenshot(stream.ToArray(), width, height);
    }
}
