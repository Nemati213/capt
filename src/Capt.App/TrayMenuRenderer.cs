using System.Drawing;
using System.Drawing.Drawing2D;
using Capt.App.Platform;
using Forms = System.Windows.Forms;
using Media = System.Windows.Media;

namespace Capt.App;

/// <summary>
/// Paints the tray menu with the colours of the current Capt theme. Colours are read on every paint,
/// so light, dark and high contrast need no separate menus.
/// </summary>
internal sealed class TrayMenuRenderer() : Forms.ToolStripProfessionalRenderer(new Palette())
{
    private static Color Theme(string key, Color fallback) =>
        System.Windows.Application.Current?.TryFindResource(key) is Media.SolidColorBrush { Color: var c }
            ? Color.FromArgb(c.R, c.G, c.B) : fallback;

    private static Color Background => Theme("CardBrush", SystemColors.Menu);
    private static Color Selection => Theme("SelectionBrush", SystemColors.Highlight);

    private static Color TextFor(Forms.ToolStripItem? item) => item switch
    {
        { Enabled: false } => Theme("DisabledTextBrush", SystemColors.GrayText),
        { Selected: true } => Theme("SelectedTextBrush", SystemColors.HighlightText),
        _ => Theme("TextBrush", SystemColors.MenuText)
    };

    /// <summary>Call before the menu opens. Windows 10 ignores the corner preference.</summary>
    internal static void Prepare(Forms.ToolStripDropDown menu)
    {
        menu.BackColor = Background;
        menu.ForeColor = Theme("TextBrush", SystemColors.MenuText);
        var round = Native.DwmRoundSmall;
        Native.DwmSetWindowAttribute(menu.Handle, Native.DwmWindowCornerPreference, ref round, sizeof(int));
    }

    protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled) return;
        var area = new Rectangle(3, 0, e.Item.Width - 7, e.Item.Height - 1);
        const int arc = 8;
        using var shape = new GraphicsPath();
        shape.AddArc(area.Left, area.Top, arc, arc, 180, 90);
        shape.AddArc(area.Right - arc, area.Top, arc, arc, 270, 90);
        shape.AddArc(area.Right - arc, area.Bottom - arc, arc, arc, 0, 90);
        shape.AddArc(area.Left, area.Bottom - arc, arc, arc, 90, 90);
        shape.CloseFigure();
        using var brush = new SolidBrush(Selection);
        var smoothing = e.Graphics.SmoothingMode;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.FillPath(brush, shape);
        e.Graphics.SmoothingMode = smoothing;
    }

    protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
    {
        // The base class draws disabled text with the system grey, which is unreadable on a dark menu.
        Forms.TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, TextFor(e.Item), e.TextFormat);
    }

    protected override void OnRenderArrow(Forms.ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = TextFor(e.Item);
        base.OnRenderArrow(e);
    }

    protected override void OnRenderItemCheck(Forms.ToolStripItemImageRenderEventArgs e)
    {
        var box = e.ImageRectangle;
        using var pen = new Pen(TextFor(e.Item), Math.Max(1.6f, box.Height / 9f))
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        var smoothing = e.Graphics.SmoothingMode;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.DrawLines(pen,
        [
            new PointF(box.Left + box.Width * 0.22f, box.Top + box.Height * 0.52f),
            new PointF(box.Left + box.Width * 0.42f, box.Top + box.Height * 0.72f),
            new PointF(box.Left + box.Width * 0.78f, box.Top + box.Height * 0.30f)
        ]);
        e.Graphics.SmoothingMode = smoothing;
    }

    private sealed class Palette : Forms.ProfessionalColorTable
    {
        private static Color Line => Theme("DividerBrush", SystemColors.ControlDark);
        public override Color ToolStripDropDownBackground => Background;
        public override Color ImageMarginGradientBegin => Background;
        public override Color ImageMarginGradientMiddle => Background;
        public override Color ImageMarginGradientEnd => Background;
        public override Color MenuBorder => Theme("ControlBorderBrush", SystemColors.ControlDark);
        public override Color SeparatorDark => Line;
        public override Color SeparatorLight => Background;
    }
}
