using Capt.Core;

namespace Capt.Core.Tests;

public class CaptureGeometryTests
{
    private static readonly MonitorDescriptor Primary =
        new("\\\\.\\DISPLAY1", new PixelRect(0, 0, 3840, 2160), new PixelRect(0, 0, 3840, 2100), true);
    private static readonly MonitorDescriptor Left =
        new("\\\\.\\DISPLAY2", new PixelRect(-1920, 200, 1920, 1080), new PixelRect(-1920, 200, 1920, 1040), false);
    private static readonly MonitorDescriptor[] Monitors = [Left, Primary];

    [Fact]
    public void FullScreenUsesPrimaryDisplay() =>
        Assert.Equal(Primary.Bounds, CaptureGeometry.ResolveSource(null, Monitors));

    [Fact]
    public void RegionIsClippedToItsDisplay()
    {
        var region = new CaptureRegion("\\\\.\\display2", new PixelRect(-100, 150, 400, 400));
        Assert.Equal(new PixelRect(-100, 200, 100, 350), CaptureGeometry.ResolveSource(region, Monitors));
    }

    [Fact]
    public void MissingDisplayAndEmptyRegionFail()
    {
        var gone = new CaptureRegion("\\\\.\\DISPLAY9", new PixelRect(0, 0, 10, 10));
        Assert.Equal("Экран недоступен.",
                     Assert.Throws<CaptureException>(() => CaptureGeometry.ResolveSource(gone, Monitors)).Message);

        var outside = new CaptureRegion("\\\\.\\DISPLAY2", new PixelRect(10, 10, 10, 10));
        Assert.Equal("Выделенная область больше не доступна. Выберите её снова.",
                     Assert.Throws<CaptureException>(() => CaptureGeometry.ResolveSource(outside, Monitors)).Message);
    }

    [Theory]
    [InlineData(3840, 2160, 2400, 1350)]
    [InlineData(1080, 3000, 864, 2400)]
    [InlineData(800, 600, 800, 600)]
    [InlineData(5000, 1, 2400, 1)]
    public void ScaleKeepsLongSideWithinLimit(int width, int height, int expectedWidth, int expectedHeight) =>
        Assert.Equal((expectedWidth, expectedHeight), CaptureGeometry.ScaleToFit(width, height, 2400));

    [Fact]
    public void SelectionIsNormalisedAndClipped()
    {
        var selection = CaptureGeometry.SelectionBetween(300, 100, -50, 400, Primary.Bounds);
        Assert.Equal(new PixelRect(0, 100, 300, 300), selection);
        Assert.True(CaptureGeometry.IsUsableSelection(selection));
        Assert.False(CaptureGeometry.IsUsableSelection(new PixelRect(5, 5, 1, 40)));
    }
}
