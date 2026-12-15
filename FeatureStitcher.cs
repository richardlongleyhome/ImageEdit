using System.Runtime.InteropServices;
using Cv = OpenCvSharp;

namespace ImageEdit;

/// <summary>
/// A second way of joining photos, used when OpenCV's own stitcher gives up. That stitcher can only use a
/// fast but weak detail finder (ORB), which finds too few reliable matches in scenes full of repeated
/// shapes (stadium seats, windows, roof beams). This one uses AKAZE, which finds many more, then:
/// works out how the camera turned between shots (and the lens's focal length, if the photos don't say),
/// levels the horizon, wraps the photos onto a cylinder (so upright lines stay upright), evens out
/// exposure differences and blends the seams.
/// </summary>
internal static class FeatureStitcher
{
    private const double WorkMegapixels = 1.5;  // size photos are matched at
    private const int MinInliers = 15;          // matches needed to trust that two photos overlap
    private const double MaxTurnError = 6;      // work pixels: further out than this, the camera moved rather than turned
    private const double MaxCanvasPixels = 400e6;

    /// <summary>One pair of overlapping photos: matching points (work scale, centred on the image middle).</summary>
    private sealed record Pair(int A, int B, Cv.Point2d[] PtsA, Cv.Point2d[] PtsB)
    {
        public Mat3 RotationAtoB; // turns a viewing direction in photo A into the same direction in photo B
    }

    /// <summary>
    /// Joins the photos (8-bit BGR). <paramref name="focalPixels"/> is the lens focal length in pixels of the
    /// full-size photo, if known. Returns the panorama, a mask of the covered area, and which photos were used;
    /// or null with the reason.
    /// </summary>
    public static (Cv.Mat Pano, Cv.Mat Cover, List<int> Used)? Stitch(IReadOnlyList<Cv.Mat> photos, double? focalPixels,
        double megapixelsPerPhoto, IProgress<string>? progress, out string? problem)
    {
        problem = null;
        int n = photos.Count;
        var full = photos[0].Size();
        double work = Math.Min(1.0, Math.Sqrt(WorkMegapixels * 1e6 / ((double)full.Width * full.Height)));

        // ---- 1. Details in each photo ----
        var keypoints = new Cv.KeyPoint[n][];
        var descriptors = new Cv.Mat[n];
        var centres = new Cv.Point2d[n];
        try
        {
            Parallel.For(0, n, i =>
            {
                using var gray = new Cv.Mat();
                Cv.Cv2.CvtColor(photos[i], gray, Cv.ColorConversionCodes.BGR2GRAY);
                using var small = gray.Resize(new Cv.Size(), work, work, Cv.InterpolationFlags.Area);
                using var akaze = Cv.AKAZE.Create();
                descriptors[i] = new Cv.Mat();
                akaze.DetectAndCompute(small, null, out keypoints[i], descriptors[i]);
                centres[i] = new Cv.Point2d(small.Width / 2.0, small.Height / 2.0);
            });

            // ---- 2. Match every pair; keep matches that agree with one consistent overlap ----
            var pairs = new List<Pair>();
            var all = (from a in Enumerable.Range(0, n) from b in Enumerable.Range(a + 1, n - a - 1) select (a, b)).ToList();
            Parallel.ForEach(all, ab =>
            {
                var pair = MatchPair(ab.a, ab.b, keypoints, descriptors, centres);
                if (pair != null) lock (pairs) pairs.Add(pair);
            });
            if (pairs.Count == 0)
            {
                problem = "Not enough matching detail was found where the photos overlap. Photos for a panorama should overlap by about a third.";
                return null;
            }

            // ---- 3. Focal length (in work pixels), then how the camera turned between each pair ----
            progress?.Report("Working out how the camera turned...");
            double diag = Math.Sqrt(centres[0].X * centres[0].X + centres[0].Y * centres[0].Y) * 2;
            // A pair that doesn't fit "the camera turned on the spot" (because it moved between shots) would
            // pull the focal length off, so drop such pairs and work it out again from the rest.
            double f = 0;
            for (int round = 0; round < 3 && pairs.Count > 0; round++)
            {
                f = EstimateFocal(pairs, focalPixels * work, diag);
                foreach (var p in pairs) p.RotationAtoB = FitRotation(p, f);
                if (pairs.RemoveAll(p => Rms(p, p.RotationAtoB, f) > MaxTurnError) == 0) break;
            }
            if (pairs.Count == 0)
            {
                problem = "The photos could not be lined up with each other. This can happen when the camera moved (rather than turned) between shots.";
                return null;
            }

            // ---- 4. Direction of every photo, starting from the best-connected one ----
            var orient = new Mat3?[n];
            int start = Enumerable.Range(0, n).OrderByDescending(i => pairs.Where(p => p.A == i || p.B == i).Sum(p => p.PtsA.Length)).First();
            orient[start] = Mat3.Identity; // camera -> world
            // Grow outwards: keep adding the strongest pair that links a placed photo to a new one.
            bool added = true;
            while (added)
            {
                added = false;
                foreach (var p in pairs.OrderByDescending(p => p.PtsA.Length))
                {
                    if (orient[p.A] is { } ma && orient[p.B] == null) orient[p.B] = ma * p.RotationAtoB.Transpose();
                    else if (orient[p.B] is { } mb && orient[p.A] == null) orient[p.A] = mb * p.RotationAtoB;
                    else continue;
                    added = true;
                    break;
                }
            }
            var used = Enumerable.Range(0, n).Where(i => orient[i] != null).ToList();
            if (used.Count < 2)
            {
                problem = "The photos could not be lined up with each other.";
                return null;
            }

            // ---- 5. Level the horizon: "up" is at right angles to every photo's left-right direction ----
            var world = LevelHorizon(used.Select(i => orient[i]!.Value).ToList());

            // ---- 6. Wrap each photo onto a cylinder ----
            progress?.Report("Bending the photos to fit...");
            double scale = megapixelsPerPhoto > 0 ? Math.Min(1.0, Math.Sqrt(megapixelsPerPhoto * 1e6 / ((double)full.Width * full.Height))) : 1.0;
            double fc = f / work * scale; // focal length at the size the panorama is made
            // Camera -> panorama rotation for each photo.
            var toPano = used.ToDictionary(i => i, i => world * orient[i]!.Value);

            var boxes = used.ToDictionary(i => i, i => Bounds(toPano[i], photos[i].Size(), fc, scale));
            double minU = boxes.Values.Min(b => b.U0), maxU = boxes.Values.Max(b => b.U1);
            double minV = boxes.Values.Min(b => b.V0), maxV = boxes.Values.Max(b => b.V1);
            if ((maxU - minU) * (maxV - minV) > MaxCanvasPixels || maxU - minU > 60000 || maxV - minV > 60000)
            {
                problem = "The photos could not be lined up sensibly (the result would be far too big).";
                return null;
            }
            int canvasW = (int)Math.Ceiling(maxU - minU), canvasH = (int)Math.Ceiling(maxV - minV);

            var warped = new Dictionary<int, (Cv.Mat Img, Cv.Mat Mask, Cv.Rect Roi)>();
            try
            {
                foreach (int i in used)
                {
                    var b = boxes[i];
                    var roi = new Cv.Rect((int)Math.Floor(b.U0 - minU), (int)Math.Floor(b.V0 - minV),
                                          (int)Math.Ceiling(b.U1 - b.U0) + 1, (int)Math.Ceiling(b.V1 - b.V0) + 1);
                    roi = roi.Intersect(new Cv.Rect(0, 0, canvasW, canvasH));
                    warped[i] = Warp(photos[i], toPano[i], fc, scale, roi, minU, minV);
                }

                // ---- 7. Even out brightness differences between the photos ----
                progress?.Report("Blending the photos together...");
                var gains = Gains(used, warped);

                // ---- 8. Blend: each photo fades out towards its edges, so seams fall between photo centres ----
                return (Blend(used, warped, gains, canvasW, canvasH, out var cover), cover, used);
            }
            finally
            {
                foreach (var w in warped.Values) { w.Img.Dispose(); w.Mask.Dispose(); }
            }
        }
        finally
        {
            foreach (var d in descriptors) d?.Dispose();
        }
    }

    // =====================================================================
    // Matching
    // =====================================================================

    private static Pair? MatchPair(int a, int b, Cv.KeyPoint[][] kp, Cv.Mat[] desc, Cv.Point2d[] centres)
    {
        if (kp[a].Length < MinInliers || kp[b].Length < MinInliers) return null;
        using var matcher = new Cv.BFMatcher(Cv.NormTypes.Hamming);
        var good = matcher.KnnMatch(desc[a], desc[b], 2)
            .Where(m => m.Length == 2 && m[0].Distance < 0.75 * m[1].Distance)
            .Select(m => m[0]).ToList();
        if (good.Count < MinInliers) return null;

        var pa = good.Select(m => new Cv.Point2d(kp[a][m.QueryIdx].Pt.X - centres[a].X, kp[a][m.QueryIdx].Pt.Y - centres[a].Y)).ToArray();
        var pb = good.Select(m => new Cv.Point2d(kp[b][m.TrainIdx].Pt.X - centres[b].X, kp[b][m.TrainIdx].Pt.Y - centres[b].Y)).ToArray();
        using var mask = new Cv.Mat();
        using var h = Cv.Cv2.FindHomography(pa, pb, Cv.HomographyMethods.Ransac, 3, mask);
        if (h.Empty()) return null;
        var inlier = new byte[good.Count];
        Marshal.Copy(mask.Data, inlier, 0, inlier.Length);
        var ia = new List<Cv.Point2d>();
        var ib = new List<Cv.Point2d>();
        for (int k = 0; k < inlier.Length; k++)
            if (inlier[k] != 0) { ia.Add(pa[k]); ib.Add(pb[k]); }
        // Same test as OpenCV's stitcher: enough agreeing matches, and not just a lucky few among many.
        if (ia.Count < MinInliers || ia.Count < 8 + 0.3 * good.Count) return null;
        return new Pair(a, b, ia.ToArray(), ib.ToArray());
    }

    // =====================================================================
    // Camera geometry
    // =====================================================================

    private static Vec3 Ray(Cv.Point2d p, double f) => new Vec3(p.X, p.Y, f).Normalized();

    /// <summary>The camera turn that best maps the viewing directions of the matches in A onto those in B.</summary>
    private static Mat3 FitRotation(Pair p, double f)
    {
        // Kabsch: rotation from the cross-covariance of matching directions.
        var m = new double[3, 3];
        for (int k = 0; k < p.PtsA.Length; k++)
        {
            var a = Ray(p.PtsA[k], f);
            var b = Ray(p.PtsB[k], f);
            for (int r = 0; r < 3; r++)
                for (int c = 0; c < 3; c++)
                    m[r, c] += a[r] * b[c];
        }
        using var cov = new Cv.Mat(3, 3, Cv.MatType.CV_64FC1);
        for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) cov.Set(r, c, m[r, c]);
        using var w = new Cv.Mat();
        using var u = new Cv.Mat();
        using var vt = new Cv.Mat();
        Cv.Cv2.SVDecomp(cov, w, u, vt);
        var U = Mat3.From(u);
        var V = Mat3.From(vt).Transpose();
        double d = Math.Sign((V * U.Transpose()).Determinant);
        var D = new Mat3(1, 0, 0, 0, 1, 0, 0, 0, d == 0 ? 1 : d);
        return V * D * U.Transpose();
    }

    /// <summary>Average distance (pixels) between where matches in A land in B after turning, and where they are.</summary>
    private static double Rms(Pair p, Mat3 r, double f)
    {
        double sum = 0;
        for (int k = 0; k < p.PtsA.Length; k++)
        {
            var d = r * Ray(p.PtsA[k], f);
            if (d.Z <= 1e-6) { sum += 1e6; continue; }
            double dx = f * d.X / d.Z - p.PtsB[k].X, dy = f * d.Y / d.Z - p.PtsB[k].Y;
            sum += dx * dx + dy * dy;
        }
        return Math.Sqrt(sum / p.PtsA.Length);
    }

    private static double TotalError(List<Pair> pairs, double f) =>
        pairs.Sum(p => { var e = Rms(p, FitRotation(p, f), f); return e * e * p.PtsA.Length; });

    /// <summary>
    /// The focal length (work pixels) that lets every pair be explained by the camera simply turning.
    /// Searched near the value from the photo's details if there is one, else over all sensible lenses.
    /// </summary>
    private static double EstimateFocal(List<Pair> pairs, double? known, double diagonal)
    {
        double lo = known is > 0 ? known.Value * 0.75 : diagonal * 0.25;
        double hi = known is > 0 ? known.Value * 1.35 : diagonal * 3;
        const int steps = 24;
        double best = lo, bestErr = double.MaxValue;
        for (int s = 0; s <= steps; s++)
        {
            double f = lo * Math.Pow(hi / lo, (double)s / steps);
            double e = TotalError(pairs, f);
            if (e < bestErr) { bestErr = e; best = f; }
        }
        // Refine between the neighbouring steps (golden-section search).
        double step = Math.Pow(hi / lo, 1.0 / steps);
        double x0 = best / step, x1 = best * step;
        const double g = 0.618033988749895;
        double c = x1 - g * (x1 - x0), d = x0 + g * (x1 - x0);
        double ec = TotalError(pairs, c), ed = TotalError(pairs, d);
        for (int it = 0; it < 20; it++)
        {
            if (ec < ed) { x1 = d; d = c; ed = ec; c = x1 - g * (x1 - x0); ec = TotalError(pairs, c); }
            else { x0 = c; c = d; ec = ed; d = x0 + g * (x1 - x0); ed = TotalError(pairs, d); }
        }
        double refined = (x0 + x1) / 2;
        return TotalError(pairs, refined) < bestErr ? refined : best;
    }

    /// <summary>
    /// A world turn that makes the panorama level: "down" is at right angles to the left-right direction of
    /// every photo, and straight ahead is the photos' average direction.
    /// </summary>
    private static Mat3 LevelHorizon(List<Mat3> cameras)
    {
        var s = new double[3, 3];
        foreach (var m in cameras)
        {
            var x = m.Column(0);
            for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) s[r, c] += x[r] * x[c];
        }
        using var sm = new Cv.Mat(3, 3, Cv.MatType.CV_64FC1);
        for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) sm.Set(r, c, s[r, c]);
        using var evals = new Cv.Mat();
        using var evecs = new Cv.Mat();
        Cv.Cv2.Eigen(sm, evals, evecs); // largest first
        var down = new Vec3(evecs.At<double>(2, 0), evecs.At<double>(2, 1), evecs.At<double>(2, 2)).Normalized();

        var avgDown = cameras.Aggregate(new Vec3(0, 0, 0), (acc, m) => acc + m.Column(1));
        var avgAhead = cameras.Aggregate(new Vec3(0, 0, 0), (acc, m) => acc + m.Column(2));
        // With the camera barely turning, the photos give no clear horizon: keep the cameras' own "down".
        if (cameras.Count < 2 || Math.Abs(down.Dot(avgDown.Normalized())) < 0.5) down = avgDown.Normalized();
        if (down.Dot(avgDown) < 0) down = -down;

        var ahead = (avgAhead - down * avgAhead.Dot(down)).Normalized();
        var right = down.Cross(ahead);
        return new Mat3(right.X, right.Y, right.Z, down.X, down.Y, down.Z, ahead.X, ahead.Y, ahead.Z); // world -> panorama
    }

    // =====================================================================
    // Cylinder
    // =====================================================================

    private readonly record struct Box(double U0, double U1, double V0, double V1);

    /// <summary>Where a photo's edges land on the cylinder (panorama pixels).</summary>
    private static Box Bounds(Mat3 toPano, Cv.Size size, double fc, double scale)
    {
        double w = size.Width * scale, h = size.Height * scale;
        double u0 = double.MaxValue, u1 = double.MinValue, v0 = double.MaxValue, v1 = double.MinValue;
        const int samples = 64;
        for (int k = 0; k <= samples; k++)
        {
            double t = (double)k / samples;
            foreach (var (x, y) in new[] { (t * w, 0.0), (t * w, h), (0.0, t * h), (w, t * h), (w / 2, t * h), (t * w, h / 2) })
            {
                var p = toPano * new Vec3(x - w / 2, y - h / 2, fc);
                double r = Math.Sqrt(p.X * p.X + p.Z * p.Z);
                double u = fc * Math.Atan2(p.X, p.Z), v = fc * p.Y / r;
                u0 = Math.Min(u0, u); u1 = Math.Max(u1, u); v0 = Math.Min(v0, v); v1 = Math.Max(v1, v);
            }
        }
        return new Box(u0, u1, v0, v1);
    }

    /// <summary>Wraps one photo onto its part of the cylinder.</summary>
    private static (Cv.Mat Img, Cv.Mat Mask, Cv.Rect Roi) Warp(Cv.Mat photo, Mat3 toPano, double fc, double scale, Cv.Rect roi, double minU, double minV)
    {
        var back = toPano.Transpose(); // panorama direction -> camera direction
        double sw = photo.Width, sh = photo.Height;
        double cx = sw / 2, cy = sh / 2, fs = fc / scale; // focal length in source pixels
        var mapX = new Cv.Mat(roi.Height, roi.Width, Cv.MatType.CV_32FC1);
        var mapY = new Cv.Mat(roi.Height, roi.Width, Cv.MatType.CV_32FC1);
        var mask = new Cv.Mat(roi.Height, roi.Width, Cv.MatType.CV_8UC1);
        try
        {
            var sin = new double[roi.Width];
            var cos = new double[roi.Width];
            for (int x = 0; x < roi.Width; x++)
            {
                double theta = (roi.X + x + 0.5 + minU) / fc;
                sin[x] = Math.Sin(theta);
                cos[x] = Math.Cos(theta);
            }
            Parallel.For(0, roi.Height, () => (new float[roi.Width], new float[roi.Width], new byte[roi.Width]), (y, _, buf) =>
            {
                var (rx, ry, rm) = buf;
                double hgt = (roi.Y + y + 0.5 + minV) / fc;
                for (int x = 0; x < roi.Width; x++)
                {
                    var d = back * new Vec3(sin[x], hgt, cos[x]);
                    if (d.Z <= 1e-6) { rx[x] = ry[x] = -1; rm[x] = 0; continue; }
                    double sx = fs * d.X / d.Z + cx, sy = fs * d.Y / d.Z + cy;
                    bool inside = sx >= 0 && sy >= 0 && sx <= sw - 1 && sy <= sh - 1;
                    rx[x] = inside ? (float)sx : -1;
                    ry[x] = inside ? (float)sy : -1;
                    rm[x] = inside ? (byte)255 : (byte)0;
                }
                Marshal.Copy(rx, 0, mapX.Ptr(y), rx.Length);
                Marshal.Copy(ry, 0, mapY.Ptr(y), ry.Length);
                Marshal.Copy(rm, 0, mask.Ptr(y), rm.Length);
                return buf;
            }, _ => { });

            var img = new Cv.Mat();
            Cv.Cv2.Remap(photo, img, mapX, mapY, Cv.InterpolationFlags.Linear, Cv.BorderTypes.Constant, Cv.Scalar.All(0));
            return (img, mask, roi);
        }
        catch
        {
            mask.Dispose();
            throw;
        }
        finally
        {
            mapX.Dispose();
            mapY.Dispose();
        }
    }

    // =====================================================================
    // Exposure and blending
    // =====================================================================

    /// <summary>
    /// A brightness factor per photo so their overlaps match (the same sums as OpenCV's gain compensator):
    /// overlaps should agree, and no factor should stray far from 1.
    /// </summary>
    private static Dictionary<int, double> Gains(List<int> used, Dictionary<int, (Cv.Mat Img, Cv.Mat Mask, Cv.Rect Roi)> warped)
    {
        int n = used.Count;
        var mean = new double[n, n];
        var count = new double[n, n];
        for (int a = 0; a < n; a++)
            for (int b = 0; b < n; b++)
            {
                if (a == b) continue;
                var wa = warped[used[a]];
                var wb = warped[used[b]];
                var common = wa.Roi.Intersect(wb.Roi);
                if (common.Width <= 0 || common.Height <= 0) continue;
                using var ma = new Cv.Mat(wa.Mask, new Cv.Rect(common.X - wa.Roi.X, common.Y - wa.Roi.Y, common.Width, common.Height));
                using var mb = new Cv.Mat(wb.Mask, new Cv.Rect(common.X - wb.Roi.X, common.Y - wb.Roi.Y, common.Width, common.Height));
                using var both = new Cv.Mat();
                Cv.Cv2.BitwiseAnd(ma, mb, both);
                int pixels = Cv.Cv2.CountNonZero(both);
                if (pixels < 100) continue;
                using var ia = new Cv.Mat(wa.Img, new Cv.Rect(common.X - wa.Roi.X, common.Y - wa.Roi.Y, common.Width, common.Height));
                using var gray = new Cv.Mat();
                Cv.Cv2.CvtColor(ia, gray, Cv.ColorConversionCodes.BGR2GRAY);
                mean[a, b] = Cv.Cv2.Mean(gray, both).Val0;
                count[a, b] = pixels;
            }

        const double errSigma = 10, gainSigma = 0.1;
        var lhs = new double[n, n];
        var rhs = new double[n];
        for (int i = 0; i < n; i++)
        {
            rhs[i] = 0;
            for (int j = 0; j < n; j++)
            {
                if (i == j || count[i, j] == 0) continue;
                double nij = count[i, j];
                lhs[i, i] += nij * (2 * mean[i, j] * mean[i, j] / (errSigma * errSigma) + 1 / (gainSigma * gainSigma));
                lhs[i, j] -= nij * 2 * mean[i, j] * mean[j, i] / (errSigma * errSigma);
                rhs[i] += nij / (gainSigma * gainSigma);
            }
            if (lhs[i, i] == 0) { lhs[i, i] = 1; rhs[i] = 1; }
        }
        using var A = new Cv.Mat(n, n, Cv.MatType.CV_64FC1);
        using var B = new Cv.Mat(n, 1, Cv.MatType.CV_64FC1);
        for (int i = 0; i < n; i++) { B.Set(i, 0, rhs[i]); for (int j = 0; j < n; j++) A.Set(i, j, lhs[i, j]); }
        using var g = new Cv.Mat();
        bool ok = Cv.Cv2.Solve(A, B, g, Cv.DecompTypes.SVD);
        var gains = new Dictionary<int, double>();
        for (int i = 0; i < n; i++)
        {
            double v = ok ? g.At<double>(i, 0) : 1;
            gains[used[i]] = double.IsFinite(v) ? Math.Clamp(v, 0.5, 2.0) : 1;
        }
        return gains;
    }

    /// <summary>
    /// Weighted average of the photos. Each photo's weight grows steeply with distance from its own edge,
    /// so in an overlap the photo whose middle is nearer wins, with a soft change-over between them.
    /// </summary>
    private static Cv.Mat Blend(List<int> used, Dictionary<int, (Cv.Mat Img, Cv.Mat Mask, Cv.Rect Roi)> warped,
        Dictionary<int, double> gains, int width, int height, out Cv.Mat cover)
    {
        using var acc = new Cv.Mat(height, width, Cv.MatType.CV_32FC3, Cv.Scalar.All(0));
        using var weights = new Cv.Mat(height, width, Cv.MatType.CV_32FC1, Cv.Scalar.All(0));
        foreach (int i in used)
        {
            var (img, mask, roi) = warped[i];
            using var dist = new Cv.Mat();
            Cv.Cv2.DistanceTransform(mask, dist, Cv.DistanceTypes.L2, Cv.DistanceTransformMasks.Mask3);
            using var w = new Cv.Mat();
            Cv.Cv2.Multiply(dist, dist, w, 1e-4);   // (dist/100)^2 ...
            Cv.Cv2.Multiply(w, dist, w, 1e-2);      // ... x dist/100 = (dist/100)^3
            using var f = new Cv.Mat();
            img.ConvertTo(f, Cv.MatType.CV_32FC3, gains[i]);
            using var w3 = new Cv.Mat();
            Cv.Cv2.Merge([w, w, w], w3);
            Cv.Cv2.Multiply(f, w3, f);
            using (var accRoi = new Cv.Mat(acc, roi)) Cv.Cv2.Add(accRoi, f, accRoi);
            using (var wRoi = new Cv.Mat(weights, roi)) Cv.Cv2.Add(wRoi, w, wRoi);
        }

        cover = new Cv.Mat();
        Cv.Cv2.Threshold(weights, cover, 0, 255, Cv.ThresholdTypes.Binary);
        cover.ConvertTo(cover, Cv.MatType.CV_8UC1);

        using var safe = new Cv.Mat();
        Cv.Cv2.Max(weights, 1e-12, safe);
        using var safe3 = new Cv.Mat();
        Cv.Cv2.Merge([safe, safe, safe], safe3);
        Cv.Cv2.Divide(acc, safe3, acc);
        var result = new Cv.Mat();
        acc.ConvertTo(result, Cv.MatType.CV_8UC3); // rounds and clamps to 0-255
        return result;
    }

    // =====================================================================
    // Small 3D maths
    // =====================================================================

    private readonly record struct Vec3(double X, double Y, double Z)
    {
        public double this[int i] => i == 0 ? X : i == 1 ? Y : Z;
        public double Dot(Vec3 o) => X * o.X + Y * o.Y + Z * o.Z;
        public Vec3 Cross(Vec3 o) => new(Y * o.Z - Z * o.Y, Z * o.X - X * o.Z, X * o.Y - Y * o.X);
        public Vec3 Normalized() { double l = Math.Sqrt(Dot(this)); return l > 0 ? new(X / l, Y / l, Z / l) : this; }
        public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Vec3 operator -(Vec3 a) => new(-a.X, -a.Y, -a.Z);
        public static Vec3 operator *(Vec3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    }

    private readonly record struct Mat3(double M00, double M01, double M02, double M10, double M11, double M12, double M20, double M21, double M22)
    {
        public static readonly Mat3 Identity = new(1, 0, 0, 0, 1, 0, 0, 0, 1);

        public static Mat3 From(Cv.Mat m) => new(
            m.At<double>(0, 0), m.At<double>(0, 1), m.At<double>(0, 2),
            m.At<double>(1, 0), m.At<double>(1, 1), m.At<double>(1, 2),
            m.At<double>(2, 0), m.At<double>(2, 1), m.At<double>(2, 2));

        public Mat3 Transpose() => new(M00, M10, M20, M01, M11, M21, M02, M12, M22);
        public Vec3 Column(int c) => c == 0 ? new(M00, M10, M20) : c == 1 ? new(M01, M11, M21) : new(M02, M12, M22);
        public double Determinant => M00 * (M11 * M22 - M12 * M21) - M01 * (M10 * M22 - M12 * M20) + M02 * (M10 * M21 - M11 * M20);

        public static Vec3 operator *(Mat3 m, Vec3 v) => new(
            m.M00 * v.X + m.M01 * v.Y + m.M02 * v.Z,
            m.M10 * v.X + m.M11 * v.Y + m.M12 * v.Z,
            m.M20 * v.X + m.M21 * v.Y + m.M22 * v.Z);

        public static Mat3 operator *(Mat3 a, Mat3 b)
        {
            var c0 = a * b.Column(0);
            var c1 = a * b.Column(1);
            var c2 = a * b.Column(2);
            return new(c0.X, c1.X, c2.X, c0.Y, c1.Y, c2.Y, c0.Z, c1.Z, c2.Z);
        }
    }
}
