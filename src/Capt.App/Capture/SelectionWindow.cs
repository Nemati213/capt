using Capt.App.Platform;
using Capt.Core;

namespace Capt.App.Capture;

/// <summary>
/// Covers one display while the user drags a rectangle. Windows dims the display with the opacity of the window,
/// and the selection is a hole in its shape, so a drag repaints only the edges.
/// </summary>
internal sealed class SelectionWindow : NativeWindow
{
    public const int EscapeHotKeyId = 0xCA70;
    private const byte ShadeAlpha = 115;
    // A fully transparent window would let the click reach the window underneath.
    private const byte InvisibleAlpha = 1;

    private readonly bool _stealth;
    private readonly Action<bool> _onDraggingChanged;
    private readonly Action<CaptureRegion?> _onFinish;
    private readonly IntPtr _cursor;
    private readonly int _border;
    private readonly SelectionHint? _hint;
    private (int X, int Y)? _start;
    private PixelRect _selection;
    private bool _isDragging;

    public SelectionWindow(MonitorDescriptor monitor, bool stealth, Action<bool> onDraggingChanged,
                           Action<CaptureRegion?> onFinish)
        : base("Выделите область мышью. Escape — отмена.", monitor.Bounds, stealth ? InvisibleAlpha : ShadeAlpha,
               stealth ? Native.WsExNoActivate : 0)
    {
        Monitor = monitor;
        _stealth = stealth;
        _onDraggingChanged = onDraggingChanged;
        _onFinish = onFinish;
        _cursor = Native.LoadCursor(IntPtr.Zero, stealth ? Native.CursorArrow : Native.CursorCross);
        if (stealth) return;
        var scale = Desktop.Scale(monitor);
        _border = Math.Max(1, (int)Math.Round(scale));
        _hint = SelectionHint.Create(monitor.Bounds, scale, Handle);
    }

    public MonitorDescriptor Monitor { get; }

    public bool TryShowHint() => _hint is null || _hint.TryShow();

    protected override void OnContentHidden() => _onFinish(null);

    protected override IntPtr? OnMessage(uint message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case Native.WmSetCursor:
                Native.SetCursor(_cursor);
                return 1;
            case Native.WmLeftDown:
                _start = Monitors.MessagePosition();
                Select(default);
                Native.SetCapture(Handle);
                return 0;
            case Native.WmMouseMove:
                Drag(leftDown: (wParam.ToInt64() & Native.MkLeftButton) != 0);
                return 0;
            case Native.WmLeftUp:
                Release();
                return 0;
            case Native.WmCaptureChanged when _start is not null:
                // Another window took the mouse, so the button release will never arrive.
                Reset();
                return 0;
            case Native.WmRightDown:
            case Native.WmClose:
            case Native.WmKeyDown when wParam.ToInt64() == Native.VkEscape:
            case Native.WmHotKey when wParam.ToInt64() == EscapeHotKeyId:
                _onFinish(null);
                return 0;
            default:
                return null;
        }
    }

    private void Drag(bool leftDown)
    {
        if (_start is null || !leftDown) return;
        if (_stealth && !_isDragging)
        {
            _isDragging = true;
            _onDraggingChanged(true);
        }
        UpdateSelection();
    }

    private void Release()
    {
        if (_start is null) return;
        UpdateSelection();
        _start = null;
        Native.ReleaseCapture();
        if (CaptureGeometry.IsUsableSelection(_selection)) _onFinish(new CaptureRegion(Monitor.Id, _selection));
        else Reset();
    }

    private void Reset()
    {
        _start = null;
        if (_isDragging)
        {
            _isDragging = false;
            _onDraggingChanged(false);
        }
        Select(default);
    }

    private void UpdateSelection()
    {
        if (_start is not { } start) return;
        var end = Monitors.MessagePosition();
        Select(CaptureGeometry.SelectionBetween(start.X, start.Y, end.X, end.Y, Monitor.Bounds));
    }

    private void Select(PixelRect selection)
    {
        if (selection == _selection) return;
        var previous = _selection;
        _selection = selection;
        if (_stealth) return;

        if (selection.IsEmpty) TryShowHint();
        else _hint?.Hide();
        var shape = Native.CreateRectRgn(0, 0, Bounds.Width, Bounds.Height);
        if (Hole(selection) is { } hole)
        {
            var cut = Native.CreateRectRgn(hole.Left, hole.Top, hole.Right, hole.Bottom);
            Native.CombineRgn(shape, shape, cut, Native.RegionDifference);
            Native.DeleteObject(cut);
        }
        Native.SetWindowRgn(Handle, shape, false);
        // Windows skips the hole, so this repaints the strip between the two rectangles and their borders.
        Native.InvalidateRect(Handle, Local(previous), false);
        Native.InvalidateRect(Handle, Local(selection), false);
        Native.UpdateWindow(Handle);
    }

    protected override void Paint(IntPtr hdc)
    {
        if (!_stealth && !_selection.IsEmpty)
        {
            var border = Local(_selection);
            Native.FillRect(hdc, border, Native.GetStockObject(Native.WhiteBrush));
            Native.ExcludeClipRect(hdc, border.Left, border.Top, border.Right, border.Bottom);
        }
        var display = new Native.Rect { Right = Bounds.Width, Bottom = Bounds.Height };
        Native.FillRect(hdc, display, Native.GetStockObject(Native.BlackBrush));
    }

    /// <summary>The selection without its border, or null while it is thinner than the border.</summary>
    private Native.Rect? Hole(PixelRect selection)
    {
        if (selection.Width <= 2 * _border || selection.Height <= 2 * _border) return null;
        var hole = Local(selection);
        return new Native.Rect
        {
            Left = hole.Left + _border, Top = hole.Top + _border,
            Right = hole.Right - _border, Bottom = hole.Bottom - _border
        };
    }

    private Native.Rect Local(PixelRect area) => new()
    {
        Left = area.X - Bounds.X, Top = area.Y - Bounds.Y,
        Right = area.Right - Bounds.X, Bottom = area.Bottom - Bounds.Y
    };

    public override void Dispose()
    {
        _start = null;
        _hint?.Dispose();
        base.Dispose();
    }
}
