using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace ImageEdit;

/// <summary>Pixel operations. Each returns a new bitmap and leaves the source untouched.</summary>
public static class ImageOps
{
    public static bool HasAlpha(Bitmap b) => Image.IsAlphaPixelFormat(b.PixelFormat);

    private static Bitmap NewLike(Bitmap src, int w, int h, PixelFormat? format = null)
    {
        var b = new Bitmap(Math.Max(1, w), Math.Max(1, h),
            format ?? (HasAlpha(src) ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb));
        b.SetResolution(src.HorizontalResolution, src.VerticalResolution);
        return b;
    }

    private static Graphics CopyGraphics(Bitmap dst)
    {
        var g = Graphics.FromImage(dst);
        g.CompositingMode = CompositingMode.SourceCopy;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        return g;
    }

    private static Graphics QualityGraphics(Bitmap dst)
    {
        var g = Graphics.FromImage(dst);
        g.CompositingMode = CompositingMode.SourceCopy;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        return g;
    }

    public static Bitmap Crop(Bitmap src, Rectangle area)
    {
        area.Intersect(new Rectangle(0, 0, src.Width, src.Height));
        if (area.Width < 1 || area.Height < 1) throw new ArgumentException("The crop area is empty.");
        return CopyArea(src, area, HasAlpha(src) ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb);
    }

    /// <summary>
    /// Exact byte copy of an area into a new bitmap (no drawing, so semi-transparent
    /// pixels keep their precise colours - edits stay lossless for PNGs).
    /// </summary>
    private static Bitmap CopyArea(Bitmap src, Rectangle area, PixelFormat format)
    {
        var b = NewLike(src, area.Width, area.Height, format);
        int bytesPerPixel = Image.GetPixelFormatSize(format) / 8;
        var from = src.LockBits(area, ImageLockMode.ReadOnly, format);
        var to = b.LockBits(new Rectangle(0, 0, area.Width, area.Height), ImageLockMode.WriteOnly, format);
        try
        {
            var row = new byte[area.Width * bytesPerPixel];
            for (int y = 0; y < area.Height; y++)
            {
                System.Runtime.InteropServices.Marshal.Copy(from.Scan0 + y * from.Stride, row, 0, row.Length);
                System.Runtime.InteropServices.Marshal.Copy(row, 0, to.Scan0 + y * to.Stride, row.Length);
            }
        }
        finally { src.UnlockBits(from); b.UnlockBits(to); }
        return b;
    }

    /// <summary>Lossless 90° rotations and flips.</summary>
    public static Bitmap RotateFlip(Bitmap src, RotateFlipType type)
    {
        var b = Crop(src, new Rectangle(0, 0, src.Width, src.Height));
        b.RotateFlip(type);
        return b;
    }

    public static Bitmap Resize(Bitmap src, int width, int height)
    {
        var b = NewLike(src, width, height);
        using var g = QualityGraphics(b);
        using var attrs = new ImageAttributes();
        attrs.SetWrapMode(WrapMode.TileFlipXY); // avoids dark edge artefacts
        g.DrawImage(src, new Rectangle(0, 0, b.Width, b.Height), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, attrs);
        return b;
    }

    /// <summary>
    /// Rotates by any angle (degrees, positive = clockwise). With <paramref name="cropCorners"/> the result is
    /// the largest rectangle of the same shape that contains no empty corners; otherwise the canvas grows
    /// and the corners are filled white (or transparent for PNGs with transparency).
    /// </summary>
    public static Bitmap Straighten(Bitmap src, double angle, bool cropCorners)
    {
        double rad = Math.Abs(angle) * Math.PI / 180, c = Math.Cos(rad), s = Math.Sin(rad);
        int w = src.Width, h = src.Height, nw, nh;
        if (cropCorners)
        {
            double k = Math.Min(w / (w * c + h * s), h / (w * s + h * c));
            nw = (int)Math.Floor(w * k);
            nh = (int)Math.Floor(h * k);
            if (nw > 20 && nh > 20) { nw -= 2; nh -= 2; } // shave the anti-aliased edge
        }
        else
        {
            nw = (int)Math.Ceiling(w * c + h * s);
            nh = (int)Math.Ceiling(w * s + h * c);
        }

        var b = NewLike(src, nw, nh);
        using var g = QualityGraphics(b);
        g.CompositingMode = CompositingMode.SourceOver;
        g.Clear(HasAlpha(src) ? Color.Transparent : Color.White);
        g.TranslateTransform(b.Width / 2f, b.Height / 2f);
        g.RotateTransform((float)angle);
        g.TranslateTransform(-w / 2f, -h / 2f);
        using var attrs = new ImageAttributes();
        if (cropCorners) attrs.SetWrapMode(WrapMode.TileFlipXY);
        g.DrawImage(src, new Rectangle(0, 0, w, h), 0, 0, w, h, GraphicsUnit.Pixel, attrs);
        return b;
    }

    /// <summary>
    /// Brightness -100..100 (0 = unchanged), colour 0..200 % (100 = unchanged, 0 = grey), or black &amp; white.
    /// Returns null when nothing changes.
    /// </summary>
    public static Adjustment? AdjustmentFor(int brightness, int colour, bool blackAndWhite, Levels? levels = null)
    {
        float sat = blackAndWhite ? 0 : colour / 100f;
        if (brightness == 0 && Math.Abs(sat - 1) < 0.001f && levels == null) return null;

        // Levels first (stretch black..white to 0..1): x' = s·x + o.
        float s = 1, o = 0;
        if (levels != null)
        {
            s = 1 / Math.Max(0.05f, levels.White - levels.Black);
            o = -levels.Black * s;
        }

        // Then colour (saturation about the luminance) and brightness. Each column of the saturation part
        // sums to 1, so the levels offset passes straight through.
        const float lr = 0.299f, lg = 0.587f, lb = 0.114f;
        float sr = (1 - sat) * lr, sg = (1 - sat) * lg, sb = (1 - sat) * lb;
        float t = brightness / 100f * 0.5f + o;
        var matrix = new ColorMatrix(
        [
            [(sr + sat) * s, sr * s, sr * s, 0, 0],
            [sg * s, (sg + sat) * s, sg * s, 0, 0],
            [sb * s, sb * s, (sb + sat) * s, 0, 0],
            [0, 0, 0, 1, 0],
            [t, t, t, 0, 1],
        ]);
        // Finally the midtone curve (applied by GDI+ after the matrix): out = in ^ gamma.
        return new Adjustment(matrix, levels?.Gamma ?? 1f);
    }

    /// <summary>Produces the final pixels for saving: colour adjustments applied, in the file's pixel format.</summary>
    public static Bitmap Render(Bitmap src, Adjustment? matrix, bool png)
    {
        var format = png && HasAlpha(src) ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb;
        if (matrix == null) return CopyArea(src, new Rectangle(0, 0, src.Width, src.Height), format);
        var b = NewLike(src, src.Width, src.Height, format);
        using var g = CopyGraphics(b);
        using var attrs = new ImageAttributes();
        matrix?.ApplyTo(attrs);
        g.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, attrs);
        return b;
    }

    /// <summary>
    /// Draws <paramref name="overlay"/> onto <paramref name="target"/> (changing it) at <paramref name="area"/>
    /// (target pixels; may reach past the edges, which are clipped). Transparent parts let the target show through.
    /// </summary>
    public static void DrawOverlay(Bitmap target, Bitmap overlay, RectangleF area)
    {
        using var g = Graphics.FromImage(target);
        g.CompositingMode = CompositingMode.SourceOver;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.SmoothingMode = SmoothingMode.HighQuality;
        using var attrs = new ImageAttributes();
        attrs.SetWrapMode(WrapMode.TileFlipXY); // no dark fringe around the overlay's edges
        var dest = new[] { area.Location, new PointF(area.Right, area.Top), new PointF(area.Left, area.Bottom) };
        lock (overlay)
            g.DrawImage(overlay, dest, new RectangleF(0, 0, overlay.Width, overlay.Height), GraphicsUnit.Pixel, attrs);
    }

    /// <summary>
    /// Sharpens (unsharp mask) by <paramref name="strength"/> 0..100, returning a new bitmap in the same format.
    /// Only brightness detail is sharpened, so no colour speckles appear, and differences below a small
    /// threshold are left alone, so flat areas such as sky or grass don't turn grainy. Transparency is kept.
    /// </summary>
    public static Bitmap Sharpen(Bitmap src, int strength)
    {
        var result = Copy(src);
        SharpenInPlace(result, strength);
        return result;
    }

    /// <summary>An exact pixel copy, in 24-bit, or 32-bit if the picture has transparency.</summary>
    public static Bitmap Copy(Bitmap src) =>
        CopyArea(src, new Rectangle(0, 0, src.Width, src.Height), HasAlpha(src) ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb);

    /// <summary>Sharpens a bitmap from <see cref="Copy"/> in place (see <see cref="Sharpen"/>).</summary>
    public static void SharpenInPlace(Bitmap result, int strength)
    {
        float amount = Math.Clamp(strength, 0, 100) / 100f * 2f; // how much edge contrast to add
        float sigma = 1f + Math.Clamp(strength, 0, 100) / 100f;  // blur radius used to find edges, 1..2 px
        const float threshold = 2f;                               // ignore tiny (noise-level) differences

        var format = HasAlpha(result) ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb;
        int bpp = format == PixelFormat.Format32bppArgb ? 4 : 3;
        int w = result.Width, h = result.Height;
        var data = result.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, format);
        try
        {
            int stride = data.Stride;
            var px = new byte[stride * h];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, px, 0, px.Length);

            // Brightness of every pixel.
            var lum = new float[w * h];
            Parallel.For(0, h, y =>
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    int i = row + x * bpp;
                    lum[y * w + x] = 0.114f * px[i] + 0.587f * px[i + 1] + 0.299f * px[i + 2];
                }
            });

            // Gaussian blur, horizontal pass.
            int radius = (int)Math.Ceiling(sigma * 3);
            var kernel = new float[radius * 2 + 1];
            float sum = 0;
            for (int k = -radius; k <= radius; k++) sum += kernel[k + radius] = MathF.Exp(-k * k / (2 * sigma * sigma));
            for (int k = 0; k < kernel.Length; k++) kernel[k] /= sum;
            var across = new float[w * h];
            Parallel.For(0, h, y =>
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    float s = 0;
                    for (int k = -radius; k <= radius; k++) s += kernel[k + radius] * lum[row + Math.Clamp(x + k, 0, w - 1)];
                    across[row + x] = s;
                }
            });

            // Vertical pass, then add back the difference between each pixel and its blurred surroundings.
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    float blurred = 0;
                    for (int k = -radius; k <= radius; k++) blurred += kernel[k + radius] * across[Math.Clamp(y + k, 0, h - 1) * w + x];
                    float detail = lum[y * w + x] - blurred;
                    if (Math.Abs(detail) <= threshold) continue;
                    float add = amount * (detail - Math.Sign(detail) * threshold);
                    int i = y * stride + x * bpp;
                    for (int c = 0; c < 3; c++) px[i + c] = (byte)Math.Clamp(px[i + c] + add + 0.5f, 0, 255);
                }
            });

            System.Runtime.InteropServices.Marshal.Copy(px, 0, data.Scan0, px.Length);
        }
        finally { result.UnlockBits(data); }
    }

    /// <summary>A small preview (fits within size × size, aspect kept) with colour adjustments applied.</summary>
    public static Bitmap CreateThumbnail(Bitmap src, int size, Adjustment? matrix)
    {
        double scale = Math.Min(1.0, Math.Min((double)size / src.Width, (double)size / src.Height));
        int w = Math.Max(1, (int)Math.Round(src.Width * scale)), h = Math.Max(1, (int)Math.Round(src.Height * scale));
        var thumb = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(thumb);
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        using var attrs = new ImageAttributes();
        attrs.SetWrapMode(WrapMode.TileFlipXY);
        matrix?.ApplyTo(attrs);
        g.DrawImage(src, new Rectangle(0, 0, w, h), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, attrs);
        return thumb;
    }
}
