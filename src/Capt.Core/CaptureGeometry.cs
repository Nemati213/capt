namespace Capt.Core;

/// <summary>A connected display in physical virtual-screen pixels.</summary>
public sealed record MonitorDescriptor(string Id, PixelRect Bounds, PixelRect WorkArea, bool IsPrimary);

public static class CaptureGeometry
{
    /// <summary>Long side of a screenshot sent to OpenRouter.</summary>
    public const int MaxScreenshotDimension = 2400;

    /// <summary>
    /// Finds the pixels to capture: the selected region clipped to its display,
    /// or the whole primary display when there is no region.
    /// </summary>
    public static PixelRect ResolveSource(CaptureRegion? region, IReadOnlyList<MonitorDescriptor> monitors)
    {
        var monitor = region is null
            ? monitors.FirstOrDefault(candidate => candidate.IsPrimary) ?? monitors.FirstOrDefault()
            : monitors.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, region.MonitorId, StringComparison.OrdinalIgnoreCase));
        if (monitor is null) throw CaptureException.DisplayUnavailable();
        if (region is null) return monitor.Bounds;

        var source = Intersect(region.Bounds, monitor.Bounds);
        if (source.IsEmpty) throw CaptureException.RegionUnavailable();
        return source;
    }

    /// <summary>Output size that keeps the aspect ratio and fits the long side into <paramref name="maxDimension"/>.</summary>
    public static (int Width, int Height) ScaleToFit(int width, int height, int maxDimension)
    {
        var scale = Math.Min(1.0, maxDimension / (double)Math.Max(width, height));
        return (Math.Max(1, (int)Math.Round(width * scale, MidpointRounding.AwayFromZero)),
                Math.Max(1, (int)Math.Round(height * scale, MidpointRounding.AwayFromZero)));
    }

    public static PixelRect Intersect(PixelRect a, PixelRect b)
    {
        var left = Math.Max(a.X, b.X);
        var top = Math.Max(a.Y, b.Y);
        var right = Math.Min(a.Right, b.Right);
        var bottom = Math.Min(a.Bottom, b.Bottom);
        return right <= left || bottom <= top ? default : new PixelRect(left, top, right - left, bottom - top);
    }

    /// <summary>Normalised rectangle between two drag points, clipped to the display.</summary>
    public static PixelRect SelectionBetween(int startX, int startY, int endX, int endY, PixelRect display)
    {
        var rect = new PixelRect(Math.Min(startX, endX), Math.Min(startY, endY),
                                 Math.Abs(startX - endX), Math.Abs(startY - endY));
        return Intersect(rect, display);
    }

    /// <summary>A drag smaller than 2×2 pixels is treated as a click and resets the selection.</summary>
    public static bool IsUsableSelection(PixelRect selection) => selection.Width >= 2 && selection.Height >= 2;
}
