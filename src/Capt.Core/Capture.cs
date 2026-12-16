namespace Capt.Core;

/// <summary>A rectangle in physical pixels of the virtual screen, origin at the top-left of the primary display.</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>An area the user selected on one display.</summary>
/// <param name="MonitorId">Device name of the display, such as <c>\\.\DISPLAY1</c>.</param>
/// <param name="Bounds">Selected area in physical virtual-screen pixels.</param>
public sealed record CaptureRegion(string MonitorId, PixelRect Bounds);

/// <summary>A captured frame kept in memory only.</summary>
public sealed class Screenshot(byte[] jpeg, int width, int height)
{
    public byte[] Jpeg { get; } = jpeg;
    public int Width { get; } = width;
    public int Height { get; } = height;
}

public interface IScreenCapture
{
    /// <summary>Captures the region, or the whole primary display when it is null, without Capt's own windows.</summary>
    Task<Screenshot> TakeScreenshotAsync(CaptureRegion? region);
}

public interface IRegionPicker
{
    /// <summary>Lets the user drag a rectangle. Returns null when the selection is cancelled.</summary>
    /// <param name="onDraggingChanged">Called with true when a drag starts and false when it returns to waiting.</param>
    Task<CaptureRegion?> SelectAsync(bool stealth, Action<bool> onDraggingChanged);
}

public sealed class CaptureException(string message) : Exception(message)
{
    public static CaptureException DisplayUnavailable() => new("Экран недоступен.");
    public static CaptureException RegionUnavailable() => new("Выделенная область больше не доступна. Выберите её снова.");
    public static CaptureException EncodingFailed() => new("Не удалось подготовить JPEG.");
}
