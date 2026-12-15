using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ImageEdit;

/// <summary>
/// What "Auto correct" decided. <see cref="Brightness"/> and <see cref="Colour"/> go on the normal sliders;
/// <see cref="Levels"/> holds any extra tone correction the sliders can't express, plus what was there before.
/// </summary>
public sealed record AutoCorrectResult(int Brightness, int Colour, Levels? Levels, IReadOnlyList<string> Changes)
{
    public bool HasChanges => Changes.Count > 0;
}

/// <summary>
/// Looks for the common problems in a photo and works out a natural-looking fix.
/// </summary>
/// <remarks>
/// The most common problem is haze: mist, a dull sky or lens flare adds an even veil of light over the
/// whole picture, so nothing is truly black and colours look weak. Taking that veil away (a small, even
/// reduction in brightness) restores real blacks, and makes colours stronger by itself, because the same
/// amount is removed from red, green and blue, leaving the differences between them larger in proportion.
/// <para>
/// A picture whose middle is dark is often fine (a shady scene under a bright sky), so it is only treated
/// as under-exposed when even its brightest parts are dull. Brightening with a midtone curve also weakens
/// colour, which is another reason it is used sparingly.
/// </para>
/// </remarks>
public static class AutoCorrect
{
    private const int SampleSize = 400;           // analyse a small copy: fast, and plenty for statistics
    private const float MaxHaze = 0.12f;          // never remove more than this veil (12 % of full brightness)
    private const float TargetSaturation = 0.30f; // typical colourfulness of a lively but natural photo
    private const double MaxColourBoost = 1.3;    // at most 30 % more colour

    public static AutoCorrectResult Analyse(Bitmap source, bool blackAndWhite, int brightnessNow, int colourNow)
    {
        using var small = Downscale(source);
        var px = ReadPixels(small);
        int n = px.Length / 3;
        var sorted = new float[n];
        for (int i = 0, j = 0; i < px.Length; i += 3, j++)
            sorted[j] = (0.299f * px[i + 2] + 0.587f * px[i + 1] + 0.114f * px[i]) / 255f;
        Array.Sort(sorted);
        float P(double p) => sorted[(int)Math.Min(n - 1, n * p)];

        // 1. Haze: the darkest tones should be (nearly) black. Light sitting there is a veil. Remove most of it
        //    (90 %), measured at the darkest half percent, so that big dark areas are not crushed to black.
        float haze = Math.Clamp(P(0.005) * 0.9f, 0, MaxHaze);
        if (haze < 0.02f) haze = 0; // already has real blacks
        int brightness = -(int)Math.Round(haze * 200 / 2) * 2; // slider moves in steps of 2 (= 1 % of brightness)
        haze = -brightness / 200f;

        // 2. Highlights that don't reach white even before the haze is removed: stretch them most of the way up.
        float hi = P(0.995);
        float white = hi < 0.85f ? 1 - (1 - hi) * 0.85f : 1;

        // 3. Exposure, judged on the corrected tones. Under-exposed only if even the bright parts are dull;
        //    over-exposed only if the midtones are pale and the dark parts aren't dark.
        float Tone(float v) => Math.Clamp(v / white - haze, 0, 1);
        float p95 = Tone(P(0.95)), p5 = Tone(P(0.05)), median = Tone(P(0.5));
        float gamma = 1;
        if (p95 < 0.55f) gamma = Math.Clamp(MathF.Log(0.75f) / MathF.Log(Math.Max(p95, 0.05f)), 0.6f, 1f);
        else if (median > 0.65f && p5 > 0.25f) gamma = Math.Clamp(MathF.Log(0.5f) / MathF.Log(median), 1f, 1.5f);
        if (Math.Abs(gamma - 1) < 0.05f) gamma = 1;
        float Final(byte v) => MathF.Pow(Tone(v / 255f), gamma);

        // 4. Colour, measured after the tone changes above (removing haze already strengthens it).
        int colour = colourNow;
        if (!blackAndWhite)
        {
            double satSum = 0;
            int satCount = 0;
            for (int i = 0; i < px.Length; i += 3)
            {
                float b = Final(px[i]), g = Final(px[i + 1]), r = Final(px[i + 2]);
                float max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
                float lum = 0.299f * r + 0.587f * g + 0.114f * b;
                if (max < 0.15f || lum < 0.08f || lum > 0.92f) continue; // too dark or bright for colour to show
                satSum += (max - min) / max;
                satCount++;
            }
            double sat = satCount > n / 20 ? satSum / satCount : 0;
            // Nearly grey on purpose (or a black & white scan): leave alone. Otherwise lift dull colour gently.
            if (sat is > 0.05 and < TargetSaturation - 0.03)
            {
                int c = (int)Math.Round(100 * Math.Clamp(TargetSaturation / sat, 1.0, MaxColourBoost) / 2) * 2;
                if (c >= 106) colour = c;
            }
        }

        static int Slider(int value, int offset) => (value + offset) / 2; // brightness -100..100 / colour 0..200 -> 0..100 %
        // Name the problem, not just the adjustment. A pale, milky picture whose middle is bright was
        // over-exposed (removing the "haze" is how it gets fixed); one whose brightest parts are dull was too dark.
        bool overExposed = (haze > 0 || gamma > 1) && P(0.5) > 0.6f && P(0.05) > 0.2f;
        bool underExposed = white < 0.75f || gamma < 1;
        var changes = new List<string>();
        if (overExposed)
            changes.Add("Darkened the pale, washed-out picture: it was too bright (over-exposed)" + (haze > 0 ? $" (Brightness {Slider(brightness, 100)}%)" : ""));
        else if (haze > 0)
            changes.Add($"Removed the misty haze that made the darkest parts grey (Brightness {Slider(brightness, 100)}%)");
        if (underExposed)
            changes.Add("Brightened the picture: it was too dark (under-exposed)");
        else if (white < 1)
            changes.Add("Brightened the highlights, which didn't quite reach white");
        if (gamma > 1 && !overExposed)
            changes.Add("Darkened the pale midtones: the picture was too bright (over-exposed)");
        if (colour != colourNow)
            changes.Add($"Strengthened the weak colours (Colour {Slider(colour, 0)}%)");

        if (changes.Count == 0) return new AutoCorrectResult(brightnessNow, colourNow, null, changes);
        var levels = new Levels(0, white, gamma, brightnessNow, colourNow, string.Join("\n", changes));
        return new AutoCorrectResult(brightness, colour, levels, changes);
    }

    private static Bitmap Downscale(Bitmap src)
    {
        float scale = Math.Min(1f, (float)SampleSize / Math.Max(src.Width, src.Height));
        int w = Math.Max(1, (int)(src.Width * scale)), h = Math.Max(1, (int)(src.Height * scale));
        var b = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(b);
        g.Clear(Color.White); // transparent areas count as white, as they are shown
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        lock (src) g.DrawImage(src, new Rectangle(0, 0, w, h), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel);
        return b;
    }

    /// <summary>Pixels as B, G, R bytes, without row padding.</summary>
    private static byte[] ReadPixels(Bitmap b)
    {
        var data = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            int row = b.Width * 3;
            var px = new byte[row * b.Height];
            for (int y = 0; y < b.Height; y++) Marshal.Copy(data.Scan0 + y * data.Stride, px, y * row, row);
            return px;
        }
        finally { b.UnlockBits(data); }
    }
}
