using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Cv = OpenCvSharp;

namespace ImageEdit;

/// <summary>Result of joining photos into a panorama.</summary>
/// <param name="Bitmap">The panorama (owned by the caller), or null if the photos could not be joined.</param>
/// <param name="Used">Indexes of the photos that ended up in the panorama (others did not overlap).</param>
/// <param name="Problem">Why the photos could not be joined, when <paramref name="Bitmap"/> is null.</param>
/// <param name="Trimmed">True if the uneven edges were cut away.</param>
public sealed record PanoramaResult(Bitmap? Bitmap, IReadOnlyList<int> Used, string? Problem, bool Trimmed);

/// <summary>
/// Joins overlapping photos into one wide picture, mainly with OpenCV's stitcher: it finds matching details
/// in the overlaps, works out how the camera turned between shots, bends the photos onto a common
/// surface, evens out exposure differences and blends the seams.
/// </summary>
public static class Panorama
{
    /// <summary>Rough peak memory needed per input pixel while stitching (measured ~24 B/px; extra for trimming).</summary>
    public const int BytesPerInputPixel = 24, BytesPerInputPixelTrimmed = 30;

    /// <summary>
    /// Stitches the photos (not shared with other threads). They are not changed or disposed.
    /// <paramref name="megapixelsPerPhoto"/> limits the size each photo is blended at (to save memory);
    /// 0 or less means full size. <paramref name="focalPixels"/> is the lens focal length in pixels, if the photos' details give it.
    /// OpenCV's stitcher is tried first (it gives the best blending); if it can't match the photos, a
    /// more thorough matcher (<see cref="FeatureStitcher"/>) has a go.
    /// </summary>
    public static PanoramaResult Stitch(IReadOnlyList<Bitmap> photos, bool trimEdges, double megapixelsPerPhoto = 0,
        IProgress<string>? progress = null, double? focalPixels = null)
    {
        var mats = new List<Cv.Mat>();
        try
        {
            foreach (var p in photos) mats.Add(ToMat(p));
            var first = StitchWithOpenCv(mats, trimEdges, megapixelsPerPhoto, progress);
            if (first.Bitmap != null) return first;

            progress?.Report("Looking more carefully for matching details...");
            var second = FeatureStitcher.Stitch(mats, focalPixels, megapixelsPerPhoto, progress, out var problem);
            if (second is not { } s) return first with { Problem = problem ?? first.Problem };
            using (s.Pano)
            using (s.Cover)
            {
                progress?.Report("Trimming the uneven edges...");
                var keep = trimEdges ? TrimmedArea(s.Cover) : null;
                using var cropped = new Cv.Mat(s.Pano, keep ?? new Cv.Rect(0, 0, s.Pano.Width, s.Pano.Height));
                return new(ToBitmap(cropped), s.Used, null, keep != null);
            }
        }
        finally
        {
            foreach (var m in mats) m.Dispose();
        }
    }

    /// <summary>
    /// The lens focal length in pixels of a photo of <paramref name="size"/>, from its EXIF details, or null
    /// if they don't say. (Only a starting point: the stitcher checks it against the photos themselves.)
    /// </summary>
    public static double? FocalLengthPixels(PropertyItem[] properties, Size size)
    {
        double? Rational(int id)
        {
            var p = properties.FirstOrDefault(x => x.Id == id);
            if (p?.Value is not { Length: >= 8 } v) return null;
            double num = BitConverter.ToUInt32(v, 0), den = BitConverter.ToUInt32(v, 4);
            return den > 0 && num > 0 ? num / den : null;
        }
        int? Short(int id) => properties.FirstOrDefault(x => x.Id == id)?.Value is { Length: >= 2 } v ? BitConverter.ToUInt16(v, 0) : null;

        double longSide = Math.Max(size.Width, size.Height);
        // The original photo's size, so a picture that has been made smaller since still works out right.
        // (Stored as 16 or 32 bits; either way the low 16 bits come first and hold any real photo width.)
        int? exifW = Short(0xA002), exifH = Short(0xA003);
        double shrink = exifW is > 0 && exifH is > 0 ? longSide / Math.Max(exifW.Value, exifH.Value) : 1;

        // Focal length (mm) x sensor resolution (pixels per inch/cm/mm).
        if (Rational(0x920A) is { } mm && Rational(0xA20E) is { } perUnit)
        {
            double unitMm = Short(0xA210) switch { 3 => 10, 4 => 1, 5 => 0.001, _ => 25.4 };
            return mm * perUnit / unitMm * shrink;
        }
        // Otherwise the 35 mm-equivalent focal length: a 35 mm frame is 36 mm across its long side.
        if (Short(0xA405) is int eq and > 0) return eq / 36.0 * longSide;
        return null;
    }

    /// <summary>
    /// The area to keep when trimming, from a mask of the covered area (white = covered), or null if
    /// trimming would change nothing or throw away most of the picture (very curved results).
    /// </summary>
    private static Cv.Rect? TrimmedArea(Cv.Mat cover)
    {
        var r = LargestCoveredRectangle(cover);
        return r.Width * (long)r.Height >= cover.Width * (long)cover.Height / 3 && r != new Cv.Rect(0, 0, cover.Width, cover.Height)
            ? r : null;
    }

    private static PanoramaResult StitchWithOpenCv(List<Cv.Mat> mats, bool trimEdges, double megapixelsPerPhoto, IProgress<string>? progress)
    {
        Cv.Stitcher? stitcher = null;
        Cv.Stitcher NewStitcher()
        {
            stitcher?.Dispose();
            stitcher = Cv.Stitcher.Create(Cv.Stitcher.Mode.Panorama);
            if (megapixelsPerPhoto > 0) stitcher.CompositingResol = megapixelsPerPhoto;
            return stitcher;
        }
        try
        {
            progress?.Report("Finding where the photos overlap...");
            NewStitcher();
            var status = stitcher!.EstimateTransform(mats);
            if (status != Cv.Stitcher.Status.OK) return new(null, [], Explain(status), false);
            var used = stitcher.Component.ToList();

            // Photos that don't overlap the others are dropped. OpenCV can't compose a second time (needed for
            // trimming) after dropping some - it reads past the end of its list and crashes - so start again
            // with only the photos that fit.
            var inStitcher = mats;
            if (used.Count < mats.Count)
            {
                inStitcher = used.Select(i => mats[i]).ToList();
                status = NewStitcher().EstimateTransform(inStitcher);
                if (status != Cv.Stitcher.Status.OK) return new(null, used, Explain(status), false);
                var kept = used;
                used = stitcher.Component.Select(i => kept[i]).ToList();
            }
            // Safe to compose again only when every photo given to the stitcher was kept, in order.
            bool canTrim = stitcher.Component.SequenceEqual(Enumerable.Range(0, inStitcher.Count));

            progress?.Report("Blending the photos together...");
            using var pano = new Cv.Mat();
            status = stitcher.ComposePanorama(pano);
            if (status != Cv.Stitcher.Status.OK || pano.Empty()) return new(null, used, Explain(status), false);

            var keep = new Cv.Rect(0, 0, pano.Width, pano.Height);
            bool trimmed = false;
            if (trimEdges && canTrim)
            {
                progress?.Report("Trimming the uneven edges...");
                // The photos are bent to fit, leaving empty (black) areas round the edges. Dark parts of the
                // photos can be black too, so find the covered area by putting plain white copies of the photos
                // through the same alignment.
                var whites = inStitcher.Select(m => new Cv.Mat(m.Size(), Cv.MatType.CV_8UC3, Cv.Scalar.All(255))).ToList();
                try
                {
                    using var cover = new Cv.Mat();
                    if (stitcher.ComposePanorama(whites, cover) == Cv.Stitcher.Status.OK && cover.Size() == pano.Size())
                    {
                        using var gray = new Cv.Mat();
                        Cv.Cv2.CvtColor(cover, gray, Cv.ColorConversionCodes.BGR2GRAY);
                        if (TrimmedArea(gray) is { } r)
                        {
                            keep = r;
                            trimmed = true;
                        }
                    }
                }
                finally { foreach (var w in whites) w.Dispose(); }
            }

            using var cropped = new Cv.Mat(pano, keep);
            return new(ToBitmap(cropped), used, null, trimmed);
        }
        finally
        {
            stitcher?.Dispose();
        }
    }

    private static string Explain(Cv.Stitcher.Status status) => status switch
    {
        Cv.Stitcher.Status.ErrorNeedMoreImgs =>
            "Not enough matching detail was found where the photos overlap. Photos for a panorama should overlap by about a third.",
        Cv.Stitcher.Status.ErrorHomographyEstFail or Cv.Stitcher.Status.ErrorCameraParamsAdjustFail =>
            "The photos could not be lined up with each other. This can happen when the camera moved (rather than turned) between shots, or the overlaps are mostly sky, water or plain walls.",
        _ => $"The panorama could not be made ({status}).",
    };

    /// <summary>
    /// The largest upright rectangle that lies entirely inside the covered (white) area of a one-channel
    /// mask. Worked out on blocks of pixels to keep it quick; a block counts as covered only if every pixel in it is.
    /// </summary>
    private static Cv.Rect LargestCoveredRectangle(Cv.Mat gray)
    {
        int w = gray.Width, h = gray.Height;
        int s = Math.Max(1, (int)Math.Ceiling(Math.Max(w, h) / 1500.0)); // block size
        int bw = (w + s - 1) / s, bh = (h + s - 1) / s;
        var blockOk = new bool[bh, bw];
        for (int by = 0; by < bh; by++) for (int bx = 0; bx < bw; bx++) blockOk[by, bx] = true;

        var row = new byte[w];
        for (int y = 0; y < h; y++)
        {
            Marshal.Copy(gray.Ptr(y), row, 0, w);
            int by = y / s;
            for (int x = 0; x < w; x++)
                if (row[x] < 250) blockOk[by, x / s] = false; // edges are blended slightly, so not quite white
        }

        // Largest rectangle of covered blocks: for each block row, the run of covered blocks above each
        // column forms a histogram; the largest rectangle under it is found with a stack.
        var heights = new int[bw + 1];
        long bestArea = 0;
        var best = new Cv.Rect(0, 0, w, h);
        var stack = new Stack<int>();
        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++) heights[bx] = blockOk[by, bx] ? heights[bx] + 1 : 0;
            heights[bw] = 0;
            stack.Clear();
            for (int bx = 0; bx <= bw; bx++)
            {
                while (stack.Count > 0 && heights[stack.Peek()] >= heights[bx])
                {
                    int hh = heights[stack.Pop()];
                    int left = stack.Count == 0 ? 0 : stack.Peek() + 1;
                    long area = (long)hh * (bx - left);
                    if (area > bestArea)
                    {
                        bestArea = area;
                        best = new Cv.Rect(left, by - hh + 1, bx - left, hh);
                    }
                }
                stack.Push(bx);
            }
        }
        if (bestArea == 0) return new Cv.Rect(0, 0, w, h);

        int x0 = best.X * s, y0 = best.Y * s;
        int x1 = Math.Min(w, (best.X + best.Width) * s), y1 = Math.Min(h, (best.Y + best.Height) * s);
        return new Cv.Rect(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>Copies a bitmap into a new 8-bit BGR OpenCV image (the same byte order as 24-bit GDI+).</summary>
    private static Cv.Mat ToMat(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        var mat = new Cv.Mat(h, w, Cv.MatType.CV_8UC3);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var row = new byte[w * 3];
            for (int y = 0; y < h; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                Marshal.Copy(row, 0, mat.Ptr(y), row.Length);
            }
        }
        finally { bmp.UnlockBits(data); }
        return mat;
    }

    private static Bitmap ToBitmap(Cv.Mat mat)
    {
        int w = mat.Width, h = mat.Height;
        var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            var row = new byte[w * 3];
            for (int y = 0; y < h; y++)
            {
                Marshal.Copy(mat.Ptr(y), row, 0, row.Length);
                Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
            }
        }
        catch
        {
            bmp.UnlockBits(data);
            bmp.Dispose();
            throw;
        }
        bmp.UnlockBits(data);
        return bmp;
    }
}
