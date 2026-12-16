using System.IO;
using Capt.Core;
using Drawing = System.Drawing;

namespace Capt.App.Tests;

/// <summary>Draws every Stealth status as a tray icon. PNGs land in %TEMP%\capt-window-renders.</summary>
public class TrayStatusIconTests
{
    [Theory]
    [InlineData(16, false)]
    [InlineData(24, true)]
    [InlineData(32, false)]
    public void EveryStatusIsDrawnInsideTheIcon(int pixels, bool lightTaskbar)
    {
        var folder = Path.Combine(Path.GetTempPath(), "capt-window-renders");
        Directory.CreateDirectory(folder);
        foreach (var status in Enum.GetValues<StealthStatus>())
        {
            var icon = StatusIconRenderer.Render(status.Code(), new Drawing.Size(pixels, pixels), lightTaskbar);
            try
            {
                using var bitmap = icon.ToBitmap();
                Assert.Equal(pixels, bitmap.Width);
                bitmap.Save(Path.Combine(folder, $"tray-{status.Code()}-{pixels}-{(lightTaskbar ? "light" : "dark")}.png"));

                // Text is drawn, and nothing touches the outer columns, so the code is not clipped.
                var inked = 0;
                for (var x = 0; x < bitmap.Width; x++)
                    for (var y = 0; y < bitmap.Height; y++)
                        if (bitmap.GetPixel(x, y).A > 64)
                        {
                            inked++;
                            Assert.True(x > 0 && x < bitmap.Width - 1, $"{status.Code()} touches the edge at {pixels}px.");
                        }
                Assert.True(inked > pixels, $"{status.Code()} is almost empty at {pixels}px.");
            }
            finally
            {
                icon.DestroyHandle();
            }
        }
    }
}
