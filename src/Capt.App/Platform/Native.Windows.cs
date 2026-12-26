using System.Runtime.InteropServices;

namespace Capt.App.Platform;

/// <summary>Plain windows and GDI drawing, used by <see cref="NativeWindow"/>.</summary>
internal static partial class Native
{
    public const uint WmPaint = 0x000F, WmClose = 0x0010, WmEraseBackground = 0x0014, WmSetCursor = 0x0020;
    public const uint WmKeyDown = 0x0100, WmMouseMove = 0x0200, WmLeftDown = 0x0201, WmLeftUp = 0x0202;
    public const uint WmRightDown = 0x0204, WmCaptureChanged = 0x0215;
    public const int MkLeftButton = 0x0001;
    public const uint WsPopup = 0x80000000;
    public const int WsExTopmost = 0x00000008;
    public const int WsExLayered = 0x00080000;
    public const uint LwaAlpha = 2;
    public const int SwHide = 0;
    public const int SwShowNoActivate = 4;
    public const int CursorArrow = 32512;
    public const int CursorCross = 32515;
    public const int WhiteBrush = 0;
    public const int BlackBrush = 4;
    public const int DcBrush = 18;
    public const int RegionDifference = 4;
    public const int TransparentBackground = 1;
    public const uint DrawCentered = 0x0001 | 0x0004 | 0x0020; // Horizontally and vertically, on a single line.

    public delegate IntPtr WindowProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WindowClass
    {
        public uint Style;
        public IntPtr Procedure;
        public int ClassExtra, WindowExtra;
        public IntPtr Instance, Icon, Cursor, Background;
        public string? MenuName;
        public string ClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct PaintInfo
    {
        public IntPtr Hdc;
        public int Erase;
        public Rect Area;
        public int Restore, Update;
        public fixed byte Reserved[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TextSize
    {
        public int Width, Height;
    }

    [DllImport("user32.dll", EntryPoint = "RegisterClassW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern ushort RegisterClass(in WindowClass description);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateWindowEx(int extendedStyle, string className, string title, uint style, int x, int y,
                                               int width, int height, IntPtr owner, IntPtr menu, IntPtr instance, IntPtr data);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    public static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool DestroyWindow(IntPtr window);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    public static extern bool UpdateWindow(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetLayeredWindowAttributes(IntPtr window, uint colorKey, byte alpha, uint flags);

    /// <summary>Windows owns <paramref name="region"/> after a successful call.</summary>
    [DllImport("user32.dll")]
    public static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);

    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    public static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    public static extern IntPtr SetCursor(IntPtr cursor);

    [DllImport("user32.dll")]
    public static extern IntPtr SetCapture(IntPtr window);

    [DllImport("user32.dll")]
    public static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    public static extern IntPtr BeginPaint(IntPtr window, out PaintInfo paint);

    [DllImport("user32.dll")]
    public static extern bool EndPaint(IntPtr window, in PaintInfo paint);

    [DllImport("user32.dll")]
    public static extern bool InvalidateRect(IntPtr window, in Rect area, bool erase);

    /// <summary>A zero <paramref name="area"/> means the whole window.</summary>
    [DllImport("user32.dll")]
    public static extern bool InvalidateRect(IntPtr window, IntPtr area, bool erase);

    [DllImport("user32.dll")]
    public static extern int FillRect(IntPtr hdc, in Rect area, IntPtr brush);

    [DllImport("user32.dll", EntryPoint = "DrawTextW", CharSet = CharSet.Unicode)]
    public static extern int DrawText(IntPtr hdc, string text, int length, ref Rect area, uint format);

    [DllImport("gdi32.dll")]
    public static extern IntPtr GetStockObject(int index);

    [DllImport("gdi32.dll")]
    public static extern int SetDCBrushColor(IntPtr hdc, int color);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

    [DllImport("gdi32.dll")]
    public static extern int CombineRgn(IntPtr result, IntPtr first, IntPtr second, int mode);

    [DllImport("gdi32.dll")]
    public static extern int ExcludeClipRect(IntPtr hdc, int left, int top, int right, int bottom);

    [DllImport("gdi32.dll", EntryPoint = "CreateFontW", CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateFont(int height, int width, int escapement, int orientation, int weight, uint italic,
                                           uint underline, uint strikeOut, uint charSet, uint outPrecision,
                                           uint clipPrecision, uint quality, uint pitchAndFamily, string face);

    [DllImport("gdi32.dll", EntryPoint = "GetTextExtentPoint32W", CharSet = CharSet.Unicode)]
    public static extern bool GetTextExtentPoint32(IntPtr hdc, string text, int length, out TextSize size);

    [DllImport("gdi32.dll")]
    public static extern uint SetTextColor(IntPtr hdc, uint color);

    [DllImport("gdi32.dll")]
    public static extern int SetBkMode(IntPtr hdc, int mode);
}
