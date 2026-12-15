using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace ImageEdit;

/// <summary>
/// How a piece of text looks. <see cref="Size"/> is the font size in picture pixels; <see cref="OutlineWidth"/> is the
/// outline thickness as a fraction of the font size (0 = no outline).
/// </summary>
public sealed record TextStyle(string Text, string FontName, float Size, Color Colour, bool Bold, bool Italic,
    bool Underline = false, StringAlignment Align = StringAlignment.Center, Color OutlineColour = default, float OutlineWidth = 0);

/// <summary>
/// Draws text as outlines (vector shapes), so it can be previewed as a small picture and then drawn into the
/// photo crisply at whatever size it has been stretched to.
/// </summary>
public static class TextOverlay
{
    /// <summary>
    /// The text's natural box at its font size: the ink plus a little margin. Placement rectangles are in
    /// proportion to this box, so the preview and the final drawing line up exactly.
    /// </summary>
    public static RectangleF NaturalBox(TextStyle style)
    {
        using var path = BuildPath(style);
        return Box(path, style);
    }

    /// <summary>Transparent picture of the text at its natural size (for previewing and placing).</summary>
    public static Bitmap Render(TextStyle style)
    {
        using var path = BuildPath(style);
        var box = Box(path, style);
        // Keep the preview a sensible size; the final drawing is done from the outlines, not from this.
        float scale = Math.Min(1f, 2400f / Math.Max(box.Width, box.Height));
        var bmp = new Bitmap(Math.Max(1, (int)Math.Ceiling(box.Width * scale)), Math.Max(1, (int)Math.Ceiling(box.Height * scale)),
            PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        Fill(g, path, box, new RectangleF(0, 0, box.Width * scale, box.Height * scale), style);
        return bmp;
    }

    /// <summary>Draws the text into <paramref name="target"/>, stretched to fill <paramref name="area"/> (target pixels).</summary>
    public static void Draw(Bitmap target, TextStyle style, RectangleF area)
    {
        using var path = BuildPath(style);
        var box = Box(path, style);
        using var g = Graphics.FromImage(target);
        Fill(g, path, box, area, style);
    }

    /// <summary>The font family to use: the one asked for if installed, otherwise a safe standard one.</summary>
    public static FontFamily Family(string name)
    {
        try { return new FontFamily(name); }
        catch (ArgumentException) { return FontFamily.GenericSansSerif; }
    }

    /// <summary>The nearest style the font actually has (some fonts come only in bold, or only in italic).</summary>
    public static FontStyle StyleFor(FontFamily family, bool bold, bool italic)
    {
        var wanted = (bold ? FontStyle.Bold : 0) | (italic ? FontStyle.Italic : 0);
        foreach (var s in new[] { wanted, wanted & ~FontStyle.Italic, wanted & ~FontStyle.Bold, FontStyle.Regular, FontStyle.Bold, FontStyle.Italic, FontStyle.Bold | FontStyle.Italic })
            if (family.IsStyleAvailable(s)) return s;
        return FontStyle.Regular;
    }

    private static GraphicsPath BuildPath(TextStyle style)
    {
        using var family = Family(style.FontName);
        var path = new GraphicsPath();
        var text = string.IsNullOrWhiteSpace(style.Text) ? " " : style.Text.Replace("\r\n", "\n");
        // Lines are lined up around x = 0: left edges, centres or right edges, depending on the alignment.
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            FormatFlags = StringFormatFlags.NoClip,
            Alignment = style.Align,
        };
        var fontStyle = StyleFor(family, style.Bold, style.Italic) | (style.Underline ? FontStyle.Underline : 0);
        path.AddString(text, family, (int)fontStyle, Math.Max(1, style.Size), PointF.Empty, format);
        return path;
    }

    /// <summary>Outline thickness in natural (font-size) units: half of it lies outside the letters.</summary>
    private static float OutlinePen(TextStyle style) =>
        style.OutlineWidth > 0 && style.OutlineColour.A > 0 ? Math.Max(0.5f, style.Size * style.OutlineWidth) * 2 : 0;

    private static RectangleF Box(GraphicsPath path, TextStyle style)
    {
        var ink = path.GetBounds();
        if (ink.Width <= 0 || ink.Height <= 0) ink = new RectangleF(0, 0, style.Size * 0.5f, style.Size);
        float margin = Math.Max(2, style.Size * 0.06f) + OutlinePen(style) / 2; // room for edges and the outline
        return RectangleF.Inflate(ink, margin, margin);
    }

    private static void Fill(Graphics g, GraphicsPath path, RectangleF box, RectangleF area, TextStyle style)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        // Map the natural box onto the placement area.
        float sx = area.Width / box.Width, sy = area.Height / box.Height;
        using var m = new Matrix();
        m.Translate(area.X, area.Y);
        m.Scale(sx, sy);
        m.Translate(-box.X, -box.Y);
        using var placed = (GraphicsPath)path.Clone();
        placed.Transform(m);

        // Outline first, then the letters on top, so the outline only shows around the outside.
        float pen = OutlinePen(style) * (sx + sy) / 2;
        if (pen > 0)
        {
            using var outline = new Pen(style.OutlineColour, pen) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawPath(outline, placed);
        }
        using var brush = new SolidBrush(style.Colour);
        g.FillPath(brush, placed);
    }
}
