using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ImageEdit;

/// <summary>Reading and writing JPG/PNG files.</summary>
public static class ImageIO
{
    private const int OrientationTag = 0x0112;

    // EXIF tags that would be stale after editing, so are not copied.
    private static readonly HashSet<int> SkippedTags =
    [
        0x501B, // Thumbnail data
        0x5090, 0x5091, // Thumbnail luminance/chrominance tables
        0xA002, 0xA003, // Pixel X/Y dimension
        0x0100, 0x0101, // Image width/height
    ];

    public static readonly string[] Extensions = [".jpg", ".jpeg", ".png"];

    public const string OpenFilter =
        "Images (*.jpg;*.jpeg;*.png)|*.jpg;*.jpeg;*.png|JPG images (*.jpg;*.jpeg)|*.jpg;*.jpeg|PNG images (*.png)|*.png";

    public static bool IsSupported(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static bool IsPng(string path) =>
        string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase);

    private static int GetOrientation(Image img)
    {
        if (!img.PropertyIdList.Contains(OrientationTag)) return 1;
        var value = img.GetPropertyItem(OrientationTag)?.Value;
        return value is { Length: >= 2 } ? BitConverter.ToUInt16(value, 0) : 1;
    }

    private static RotateFlipType RotateFlipFor(int orientation) => orientation switch
    {
        2 => RotateFlipType.RotateNoneFlipX,
        3 => RotateFlipType.Rotate180FlipNone,
        4 => RotateFlipType.Rotate180FlipX,
        5 => RotateFlipType.Rotate90FlipX,
        6 => RotateFlipType.Rotate90FlipNone,
        7 => RotateFlipType.Rotate270FlipX,
        8 => RotateFlipType.Rotate270FlipNone,
        _ => RotateFlipType.RotateNoneFlipNone,
    };

    /// <summary>Reads the displayed size (EXIF orientation applied) from the file header only - fast.</summary>
    public static Size ReadSize(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var img = Image.FromStream(fs, useEmbeddedColorManagement: false, validateImageData: false);
        var swap = GetOrientation(img) is >= 5 and <= 8;
        return swap ? new Size(img.Height, img.Width) : new Size(img.Width, img.Height);
    }

    /// <summary>
    /// Fully decodes an image into an editable bitmap (upright, file not kept locked).
    /// JPGs become 24-bit; PNGs keep transparency if they have any.
    /// </summary>
    public static (Bitmap Bitmap, PropertyItem[] Properties) Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        bool png = IsPng(path);
        // PNGs are read with their exact stored pixel values: colour management (gamma/ICC
        // chunks) would shift them, so a save would no longer match the original.
        using var img = Image.FromStream(new MemoryStream(bytes), useEmbeddedColorManagement: !png, validateImageData: true);
        var props = png ? [] : img.PropertyItems;
        img.RotateFlip(RotateFlipFor(GetOrientation(img)));

        if (png)
        {
            // Decode to 32-bit first so no transparency is lost (palette PNGs can hide it),
            // then drop to 24-bit only if every pixel turns out fully opaque.
            var argb = DrawInto(img, PixelFormat.Format32bppArgb);
            if (HasTransparency(argb)) return (argb, props);
            using (argb) return (DrawInto(argb, PixelFormat.Format24bppRgb), props);
        }

        return (DrawInto(img, PixelFormat.Format24bppRgb), props);
    }

    /// <summary>Copies an image pixel-for-pixel into a new bitmap of the given format.</summary>
    private static Bitmap DrawInto(Image img, PixelFormat format)
    {
        var bmp = new Bitmap(img.Width, img.Height, format);
        bmp.SetResolution(ValidDpi(img.HorizontalResolution), ValidDpi(img.VerticalResolution));
        if (img is Bitmap src)
        {
            // Copy the raw bytes: drawing would round the colours of semi-transparent pixels.
            var rect = new Rectangle(0, 0, img.Width, img.Height);
            var from = src.LockBits(rect, ImageLockMode.ReadOnly, format);
            var to = bmp.LockBits(rect, ImageLockMode.WriteOnly, format);
            try
            {
                var row = new byte[Math.Min(Math.Abs(from.Stride), Math.Abs(to.Stride))];
                for (int y = 0; y < img.Height; y++)
                {
                    Marshal.Copy(from.Scan0 + y * from.Stride, row, 0, row.Length);
                    Marshal.Copy(row, 0, to.Scan0 + y * to.Stride, row.Length);
                }
            }
            finally { src.UnlockBits(from); bmp.UnlockBits(to); }
            return bmp;
        }
        using (var g = Graphics.FromImage(bmp))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(img, new Rectangle(0, 0, img.Width, img.Height), 0, 0, img.Width, img.Height, GraphicsUnit.Pixel);
        }
        return bmp;
    }

    private static bool HasTransparency(Bitmap argb)
    {
        var data = argb.LockBits(new Rectangle(0, 0, argb.Width, argb.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var row = new byte[argb.Width * 4];
            for (int y = 0; y < argb.Height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                for (int i = 3; i < row.Length; i += 4)
                    if (row[i] != 255) return true;
            }
            return false;
        }
        finally { argb.UnlockBits(data); }
    }

    private static float ValidDpi(float dpi) => dpi is > 1 and < 10000 ? dpi : 96;

    /// <summary>
    /// Saves as JPG (maximum quality 100, EXIF kept) or PNG. Writes to a temp file first so a
    /// failure never leaves a half-written file, then moves it into place (overwriting).
    /// </summary>
    public static void Save(Bitmap bmp, string path, bool png, PropertyItem[] properties, long jpegQuality = 100)
    {
        if (!png)
        {
            // Carry over EXIF metadata (camera, date taken...). Pixels are upright, so orientation = 1.
            foreach (var prop in properties)
            {
                if (SkippedTags.Contains(prop.Id)) continue;
                try
                {
                    if (prop.Id == OrientationTag) prop.Value = BitConverter.GetBytes((ushort)1);
                    bmp.SetPropertyItem(prop);
                }
                catch { /* some tags can't be written back; ignore */ }
            }
        }

        var temp = path + ".saving.tmp";
        try
        {
            if (png)
            {
                bmp.Save(temp, ImageFormat.Png);
            }
            else
            {
                var encoder = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
                using var encParams = new EncoderParameters(1);
                encParams.Param[0] = new EncoderParameter(Encoder.Quality, jpegQuality);
                bmp.Save(temp, encoder, encParams);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}

/// <summary>Free physical memory, used to warn before loading too many images.</summary>
public static class SystemMemory
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

    private static MemoryStatusEx? Status()
    {
        var s = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref s) ? s : null;
    }

    /// <summary>Physical memory not in use right now.</summary>
    public static long AvailableBytes => Status() is { } s ? (long)s.AvailPhys : 4L << 30;

    /// <summary>All physical memory (RAM) in the computer.</summary>
    public static long TotalBytes => Status() is { } s ? (long)s.TotalPhys : 8L << 30;

    /// <summary>
    /// How much more memory Windows can hand out before it truly runs out (RAM plus page file,
    /// minus what is already promised to programs). Going past this makes loading fail.
    /// </summary>
    public static long CommitAvailableBytes => Status() is { } s ? (long)s.AvailPageFile : 4L << 30;

    public static string Format(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1L << 20):0} MB";
}
