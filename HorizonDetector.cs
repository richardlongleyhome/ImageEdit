using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ImageEdit;

/// <summary>
/// Finds how far a picture should be rotated so that its horizon (and other strong straight
/// lines, such as building edges) become level/upright.
/// </summary>
/// <remarks>
/// The picture is shrunk, edges are found with a Sobel filter, and every candidate angle is tested
/// by projecting the near-horizontal edges onto rows (and near-vertical edges onto columns).
/// When the angle is right, the edge energy piles up in a few rows/columns, so the sum of
/// squares of the projection peaks.
/// </remarks>
public static class HorizonDetector
{
    private const int WorkSize = 640;
    private const double MaxAngle = 20;

    /// <summary>
    /// Returns the rotation to apply in degrees (positive = clockwise, as used by
    /// <see cref="ImageOps.Straighten"/>), or null if no clear horizon or straight lines were found.
    /// </summary>
    public static double? Detect(Bitmap src)
    {
        float scale = Math.Min(1f, (float)WorkSize / Math.Max(src.Width, src.Height));
        int w = Math.Max(16, (int)(src.Width * scale)), h = Math.Max(16, (int)(src.Height * scale));
        var gray = new float[w * h];

        using (var small = new Bitmap(w, h, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(src, new Rectangle(0, 0, w, h), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel);
            }
            var data = small.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                var row = new byte[data.Stride];
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, data.Stride);
                    for (int x = 0; x < w; x++)
                        gray[y * w + x] = 0.114f * row[x * 3] + 0.587f * row[x * 3 + 1] + 0.299f * row[x * 3 + 2];
                }
            }
            finally { small.UnlockBits(data); }
        }
        return Analyse(gray, w, h);
    }

    internal static double? Analyse(float[] gray, int w, int h)
    {
        // Sobel gradients.
        var gx = new float[w * h];
        var gy = new float[w * h];
        var mags = new List<float>(w * h);
        const int margin = 3;
        for (int y = margin; y < h - margin; y++)
        {
            for (int x = margin; x < w - margin; x++)
            {
                int i = y * w + x;
                float a = gray[i - w - 1], b = gray[i - w], c = gray[i - w + 1];
                float d = gray[i - 1], f = gray[i + 1];
                float g = gray[i + w - 1], hh = gray[i + w], k = gray[i + w + 1];
                gx[i] = (c + 2 * f + k) - (a + 2 * d + g);
                gy[i] = (g + 2 * hh + k) - (a + 2 * b + c);
                mags.Add(MathF.Abs(gx[i]) + MathF.Abs(gy[i]));
            }
        }
        if (mags.Count == 0) return null;

        // Keep only the strongest ~10% of edges.
        mags.Sort();
        float threshold = Math.Max(40f, mags[(int)(mags.Count * 0.90)]);

        float cx = w / 2f, cy = h / 2f;
        var horiz = new List<(float X, float Y, float W)>();
        var vert = new List<(float X, float Y, float W)>();
        for (int y = margin; y < h - margin; y++)
        {
            for (int x = margin; x < w - margin; x++)
            {
                int i = y * w + x;
                float ax = MathF.Abs(gx[i]), ay = MathF.Abs(gy[i]);
                if (ax + ay < threshold) continue;
                if (ay > 2 * ax) horiz.Add((x - cx, y - cy, ay));      // edge running left-right
                else if (ax > 2 * ay) vert.Add((x - cx, y - cy, ax));  // edge running up-down
            }
        }
        if (horiz.Count + vert.Count < 60) return null;

        int bins = (int)Math.Ceiling(Math.Sqrt(w * w + h * h)) + 4;
        var bh = new double[bins];
        var bv = new double[bins];

        double Score(double deg)
        {
            double rad = deg * Math.PI / 180, s = Math.Sin(rad), c = Math.Cos(rad);
            Array.Clear(bh);
            Array.Clear(bv);
            int off = bins / 2;
            // Same transform GDI+ RotateTransform uses: x' = x cos - y sin, y' = x sin + y cos.
            foreach (var p in horiz) Accumulate(bh, p.X * s + p.Y * c + off, p.W);
            foreach (var p in vert) Accumulate(bv, p.X * c - p.Y * s + off, p.W);
            double total = 0;
            for (int i = 0; i < bins; i++) total += bh[i] * bh[i] + bv[i] * bv[i];
            return total;
        }

        // Coarse search, then refine around the best.
        var coarse = new List<(double Angle, double Score)>();
        for (double a = -MaxAngle; a <= MaxAngle + 1e-9; a += 0.25) coarse.Add((a, Score(a)));
        var best = coarse.MaxBy(t => t.Score);
        for (double a = best.Angle - 0.25; a <= best.Angle + 0.25 + 1e-9; a += 0.05)
        {
            var sc = Score(a);
            if (sc > best.Score) best = (a, sc);
        }

        // Reject weak or edge-of-range results: there is no clear dominant line.
        var sorted = coarse.Select(t => t.Score).Order().ToList();
        double median = sorted[sorted.Count / 2];
        if (best.Score < median * 1.25 || Math.Abs(best.Angle) > MaxAngle - 0.5) return null;

        return Math.Round(best.Angle, 1);
    }

    private static void Accumulate(double[] bins, double pos, float weight)
    {
        int i = (int)Math.Floor(pos);
        if (i < 0 || i + 1 >= bins.Length) return;
        double frac = pos - i;
        bins[i] += weight * (1 - frac);
        bins[i + 1] += weight * frac;
    }
}
