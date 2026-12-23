using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.Capture;

/// <summary>The pill at the top of the display that explains how to select. Clicks pass through it.</summary>
internal sealed class SelectionHint : NativeWindow
{
    private const string Text = "Выделите область мышью  ·  Esc — отмена";
    private const byte Alpha = 230;
    private readonly IntPtr _font;

    private SelectionHint(PixelRect bounds, IntPtr font, IntPtr owner)
        : base(Text, bounds, Alpha, Native.WsExNoActivate | Native.WsExTransparent, owner)
    {
        _font = font;
        // The ends of a pill are half circles. Windows takes over the region.
        Native.SetWindowRgn(Handle, Native.CreateRoundRectRgn(0, 0, bounds.Width + 1, bounds.Height + 1,
                                                              bounds.Height, bounds.Height), false);
    }

    /// <param name="owner">The selection window. An owned window always stays above its owner.</param>
    public static SelectionHint Create(PixelRect display, double scale, IntPtr owner)
    {
        int Pixels(double units) => (int)Math.Round(units * scale);
        const int medium = 500, defaultCharSet = 1, antialiased = 4;
        var font = Native.CreateFont(-Pixels(14), 0, 0, 0, medium, 0, 0, 0, defaultCharSet, 0, 0, antialiased, 0, "Segoe UI");
        var hdc = Native.GetDC(IntPtr.Zero);
        var previous = Native.SelectObject(hdc, font);
        Native.GetTextExtentPoint32(hdc, Text, Text.Length, out var size);
        Native.SelectObject(hdc, previous);
        Native.ReleaseDC(IntPtr.Zero, hdc);
        var (width, height) = (size.Width + Pixels(28), size.Height + Pixels(14));
        return new SelectionHint(new PixelRect(display.X + (display.Width - width) / 2, display.Y + Pixels(45), width, height),
                                 font, owner);
    }

    protected override void Paint(IntPtr hdc)
    {
        var area = new Native.Rect { Right = Bounds.Width, Bottom = Bounds.Height };
        Native.FillRect(hdc, area, Native.GetStockObject(Native.BlackBrush));
        var previous = Native.SelectObject(hdc, _font);
        Native.SetTextColor(hdc, 0xFFFFFF);
        Native.SetBkMode(hdc, Native.TransparentBackground);
        Native.DrawText(hdc, Text, Text.Length, ref area, Native.DrawCentered);
        Native.SelectObject(hdc, previous);
    }

    public override void Dispose()
    {
        base.Dispose();
        Native.DeleteObject(_font);
    }
}
