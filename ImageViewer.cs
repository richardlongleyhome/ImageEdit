using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace ImageEdit;

/// <summary>
/// Shows one image with zoom (mouse wheel, buttons), panning (drag) and an optional crop rectangle.
/// Colour adjustments are applied on the fly while drawing.
/// </summary>
public sealed class ImageViewer : Control
{
    public const float MinZoom = 0.02f, MaxZoom = 16f;
    private static readonly float[] ZoomSteps =
        [0.02f, 0.03f, 0.05f, 0.0625f, 0.08f, 0.1f, 0.125f, 0.15f, 0.2f, 0.25f, 0.33f, 0.5f, 0.67f, 0.75f, 1f, 1.5f, 2f, 3f, 4f, 6f, 8f, 12f, 16f];

    private Bitmap? _image;
    private Size _imageSize; // remembered separately: the previous bitmap may already be disposed when replaced
    private ImageAttributes _attrs = NewAttributes(null);
    private int _attrsVersion;
    private float _zoom = 1;
    private PointF _origin;
    private bool _fit = true;
    private string? _message;

    // Downscaled copy used when zoomed out (drawing a huge image every paint is slow).
    private Bitmap? _cache;
    private Bitmap? _cacheSource;
    private float _cacheZoom;
    private int _cacheVersion = -1;
    private readonly System.Windows.Forms.Timer _cacheTimer = new() { Interval = 90 };

    // Panning
    private bool _panning;
    private Point _panStart;
    private PointF _panOrigin;

    // Cropping
    private enum Hit { None, Move, N, S, E, W, NE, NW, SE, SW, New }
    private bool _cropMode;
    private RectangleF _crop;
    private float _cropAspect;
    private Hit _dragHit;
    private PointF _dragStart;
    private RectangleF _dragStartRect;

    // Overlay placement
    private enum OverlayHit { None, Move, NW, NE, SW, SE }
    private Bitmap? _overlay;        // owned by the caller
    private Bitmap? _overlayPreview; // smaller copy for quick drawing (owned here)
    private RectangleF _overlayRect;
    private OverlayHit _overlayHit;
    private PointF _overlayDragStart;
    private RectangleF _overlayDragRect;

    public event EventHandler? ZoomChanged;
    public event EventHandler? CropChanged;
    public event EventHandler? OverlayChanged;

    public ImageViewer()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        BackColor = Color.FromArgb(38, 38, 38);
        ForeColor = Color.Gainsboro;
        TabStop = true;
        _cacheTimer.Tick += (_, _) =>
        {
            _cacheTimer.Stop();
            if (_image != null && _zoom < 1) { BuildCache(); Invalidate(); }
        };
    }

    public Bitmap? Image => _image;
    public float Zoom => _zoom;
    public bool IsFit => _fit;

    /// <summary>Text shown when there is no image (e.g. "Loading...").</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string? Message
    {
        get => _message;
        set { _message = value; Invalidate(); }
    }

    private static ImageAttributes NewAttributes(Adjustment? matrix)
    {
        var a = new ImageAttributes();
        a.SetWrapMode(WrapMode.TileFlipXY);
        matrix?.ApplyTo(a);
        return a;
    }

    /// <summary>Shows an image. With <paramref name="resetView"/> the view fits the window; otherwise zoom is kept.</summary>
    public void SetImage(Bitmap? image, bool resetView)
    {
        bool sizeChanged = image == null || _image == null || image.Size != _imageSize;
        _image = image;
        _imageSize = image?.Size ?? Size.Empty;
        if (resetView || (_fit && sizeChanged)) FitToWindow();
        else { ClampOrigin(); Invalidate(); }
        if (_cropMode && sizeChanged) ResetCrop();
    }

    public void SetAdjustment(Adjustment? matrix)
    {
        var old = _attrs;
        _attrs = NewAttributes(matrix);
        old.Dispose();
        _attrsVersion++;
        Invalidate();
    }

    // ---------- Zoom & pan ----------

    public void FitToWindow()
    {
        _fit = true;
        if (_image == null) { Invalidate(); ZoomChanged?.Invoke(this, EventArgs.Empty); return; }
        int pad = LogicalToDeviceUnits(12);
        float zw = (ClientSize.Width - 2 * pad) / (float)_image.Width;
        float zh = (ClientSize.Height - 2 * pad) / (float)_image.Height;
        _zoom = Math.Clamp(Math.Min(1f, Math.Min(zw, zh)), MinZoom, MaxZoom);
        ClampOrigin();
        Invalidate();
        ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetZoom(float zoom) => ZoomAt(zoom, new PointF(ClientSize.Width / 2f, ClientSize.Height / 2f));

    public void ZoomIn() => SetZoom(ZoomSteps.FirstOrDefault(z => z > _zoom * 1.01f, MaxZoom));
    public void ZoomOut() => SetZoom(ZoomSteps.LastOrDefault(z => z < _zoom / 1.01f, MinZoom));

    private void ZoomAt(float zoom, PointF screen)
    {
        if (_image == null) return;
        zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        var img = ToImage(screen);
        _zoom = zoom;
        _fit = false;
        _origin = new PointF(screen.X - img.X * zoom, screen.Y - img.Y * zoom);
        ClampOrigin();
        Invalidate();
        ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Centres the image if it is smaller than the window; otherwise keeps it covering the window.</summary>
    private void ClampOrigin()
    {
        if (_image == null) return;
        float w = _image.Width * _zoom, h = _image.Height * _zoom;
        float x = w <= ClientSize.Width ? (ClientSize.Width - w) / 2 : Math.Clamp(_origin.X, ClientSize.Width - w, 0);
        float y = h <= ClientSize.Height ? (ClientSize.Height - h) / 2 : Math.Clamp(_origin.Y, ClientSize.Height - h, 0);
        _origin = new PointF(x, y);
    }

    private PointF ToImage(PointF screen) => new((screen.X - _origin.X) / _zoom, (screen.Y - _origin.Y) / _zoom);

    private RectangleF ToScreen(RectangleF r) =>
        new(_origin.X + r.X * _zoom, _origin.Y + r.Y * _zoom, r.Width * _zoom, r.Height * _zoom);

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_fit) FitToWindow();
        else { ClampOrigin(); Invalidate(); }
    }

    // ---------- Painting ----------

    private bool CacheValid =>
        _cache != null && ReferenceEquals(_cacheSource, _image) && _cacheZoom == _zoom && _cacheVersion == _attrsVersion;

    private void BuildCache()
    {
        if (_image == null) return;
        int w = Math.Max(1, (int)Math.Round(_image.Width * _zoom)), h = Math.Max(1, (int)Math.Round(_image.Height * _zoom));
        var cache = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(cache))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            lock (_image)
                g.DrawImage(_image, new Rectangle(0, 0, w, h), 0, 0, _image.Width, _image.Height, GraphicsUnit.Pixel, _attrs);
        }
        _cache?.Dispose();
        _cache = cache;
        _cacheSource = _image;
        _cacheZoom = _zoom;
        _cacheVersion = _attrsVersion;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        if (_image == null)
        {
            if (!string.IsNullOrEmpty(_message))
                TextRenderer.DrawText(g, _message, Font, ClientRectangle, ForeColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            return;
        }

        if (_zoom < 1)
        {
            if (!CacheValid)
            {
                if (_cache != null && ReferenceEquals(_cacheSource, _image))
                {
                    // Draw the old cache stretched for now; rebuild once things settle.
                    if (!_cacheTimer.Enabled) _cacheTimer.Start();
                }
                else BuildCache();
            }
            if (_cache != null)
            {
                bool exact = CacheValid;
                g.InterpolationMode = exact ? InterpolationMode.NearestNeighbor : InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                var dest = exact
                    ? new RectangleF(MathF.Round(_origin.X), MathF.Round(_origin.Y), _cache.Width, _cache.Height)
                    : new RectangleF(_origin.X, _origin.Y, _image.Width * _zoom, _image.Height * _zoom);
                g.DrawImage(_cache, dest);
            }
        }
        else
        {
            // Draw only the visible part, straight from the full-size image.
            var full = new RectangleF(_origin.X, _origin.Y, _image.Width * _zoom, _image.Height * _zoom);
            var vis = RectangleF.Intersect(full, ClientRectangle);
            if (!vis.IsEmpty)
            {
                int sx = Math.Max(0, (int)Math.Floor((vis.X - _origin.X) / _zoom));
                int sy = Math.Max(0, (int)Math.Floor((vis.Y - _origin.Y) / _zoom));
                int ex = Math.Min(_image.Width, (int)Math.Ceiling((vis.Right - _origin.X) / _zoom));
                int ey = Math.Min(_image.Height, (int)Math.Ceiling((vis.Bottom - _origin.Y) / _zoom));
                var dest = Rectangle.Round(new RectangleF(_origin.X + sx * _zoom, _origin.Y + sy * _zoom, (ex - sx) * _zoom, (ey - sy) * _zoom));
                g.InterpolationMode = _zoom >= 2 ? InterpolationMode.NearestNeighbor : InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                lock (_image)
                    g.DrawImage(_image, dest, sx, sy, ex - sx, ey - sy, GraphicsUnit.Pixel, _attrs);
            }
        }

        if (_cropMode) DrawCrop(g);
        if (_overlay != null) DrawOverlayPreview(g);
    }

    // ---------- Cropping ----------

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool CropMode
    {
        get => _cropMode;
        set
        {
            if (_cropMode == value) return;
            _cropMode = value;
            if (value) ResetCrop();
            Cursor = Cursors.Default;
            Invalidate();
        }
    }

    /// <summary>Width ÷ height to keep, or 0 for free.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public float CropAspect
    {
        get => _cropAspect;
        set
        {
            _cropAspect = value;
            if (_cropMode) ResetCrop();
        }
    }

    /// <summary>The crop rectangle in image pixels.</summary>
    public Rectangle CropPixels
    {
        get
        {
            if (_image == null) return Rectangle.Empty;
            var r = Rectangle.Round(_crop);
            r.Intersect(new Rectangle(0, 0, _image.Width, _image.Height));
            return r;
        }
    }

    private void ResetCrop()
    {
        if (_image == null) return;
        // Start within the part of the picture that is on screen (all of it unless zoomed in).
        var view = VisibleImageArea();
        float W = view.Width, H = view.Height;
        if (_cropAspect > 0)
        {
            float w = W, h = W / _cropAspect;
            if (h > H) { h = H; w = H * _cropAspect; }
            w *= 0.9f; h *= 0.9f;
            _crop = new RectangleF(view.X + (W - w) / 2, view.Y + (H - h) / 2, w, h);
        }
        else
        {
            _crop = new RectangleF(view.X + W * 0.05f, view.Y + H * 0.05f, W * 0.9f, H * 0.9f);
        }
        Invalidate();
        CropChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The part of the picture currently visible in the window, in image pixels.</summary>
    private RectangleF VisibleImageArea()
    {
        var full = new RectangleF(0, 0, _image!.Width, _image.Height);
        var tl = ToImage(PointF.Empty);
        var br = ToImage(new PointF(ClientSize.Width, ClientSize.Height));
        var visible = RectangleF.Intersect(full, RectangleF.FromLTRB(tl.X, tl.Y, br.X, br.Y));
        return visible.Width >= 1 && visible.Height >= 1 ? visible : full;
    }

    private void DrawCrop(Graphics g)
    {
        var r = ToScreen(_crop);
        g.SmoothingMode = SmoothingMode.None;
        using (var region = new Region(ClientRectangle))
        using (var shade = new SolidBrush(Color.FromArgb(150, 0, 0, 0)))
        {
            region.Exclude(r);
            g.FillRegion(shade, region);
        }

        using (var thirds = new Pen(Color.FromArgb(90, 255, 255, 255)))
        {
            for (int i = 1; i <= 2; i++)
            {
                g.DrawLine(thirds, r.X + r.Width * i / 3, r.Y, r.X + r.Width * i / 3, r.Bottom);
                g.DrawLine(thirds, r.X, r.Y + r.Height * i / 3, r.Right, r.Y + r.Height * i / 3);
            }
        }
        using (var border = new Pen(Color.White, 1))
            g.DrawRectangle(border, r.X, r.Y, r.Width, r.Height);

        int hs = LogicalToDeviceUnits(8);
        foreach (var p in HandlePoints(r))
        {
            var hr = new RectangleF(p.X - hs / 2f, p.Y - hs / 2f, hs, hs);
            g.FillRectangle(Brushes.White, hr);
            g.DrawRectangle(Pens.Black, hr.X, hr.Y, hr.Width, hr.Height);
        }

        var size = CropPixels.Size;
        var label = $"{size.Width} × {size.Height}";
        var ts = TextRenderer.MeasureText(label, Font);
        var lr = new Rectangle((int)r.X + 4, (int)r.Y + 4, ts.Width + 8, ts.Height + 4);
        using (var bg = new SolidBrush(Color.FromArgb(170, 0, 0, 0))) g.FillRectangle(bg, lr);
        TextRenderer.DrawText(g, label, Font, lr, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    private static PointF[] HandlePoints(RectangleF r) =>
    [
        new(r.Left, r.Top), new(r.Right, r.Top), new(r.Left, r.Bottom), new(r.Right, r.Bottom),
        new(r.Left + r.Width / 2, r.Top), new(r.Left + r.Width / 2, r.Bottom),
        new(r.Left, r.Top + r.Height / 2), new(r.Right, r.Top + r.Height / 2),
    ];

    private Hit HitTest(Point p)
    {
        var r = ToScreen(_crop);
        float t = LogicalToDeviceUnits(8);
        bool nearL = Math.Abs(p.X - r.Left) <= t, nearR = Math.Abs(p.X - r.Right) <= t;
        bool nearT = Math.Abs(p.Y - r.Top) <= t, nearB = Math.Abs(p.Y - r.Bottom) <= t;
        bool inX = p.X >= r.Left - t && p.X <= r.Right + t, inY = p.Y >= r.Top - t && p.Y <= r.Bottom + t;
        if (nearT && nearL) return Hit.NW;
        if (nearT && nearR) return Hit.NE;
        if (nearB && nearL) return Hit.SW;
        if (nearB && nearR) return Hit.SE;
        if (nearT && inX) return Hit.N;
        if (nearB && inX) return Hit.S;
        if (nearL && inY) return Hit.W;
        if (nearR && inY) return Hit.E;
        if (r.Contains(p)) return Hit.Move;
        return Hit.New;
    }

    private static Cursor CursorFor(Hit hit) => hit switch
    {
        Hit.NW or Hit.SE => Cursors.SizeNWSE,
        Hit.NE or Hit.SW => Cursors.SizeNESW,
        Hit.N or Hit.S => Cursors.SizeNS,
        Hit.E or Hit.W => Cursors.SizeWE,
        Hit.Move => Cursors.SizeAll,
        _ => Cursors.Cross,
    };

    /// <summary>Rectangle from a fixed corner to the mouse, kept inside the image and to the aspect ratio.</summary>
    private RectangleF CornerRect(PointF anchor, PointF p)
    {
        float W = _image!.Width, H = _image.Height;
        float dx = p.X - anchor.X, dy = p.Y - anchor.Y;
        int sx = dx < 0 ? -1 : 1, sy = dy < 0 ? -1 : 1;
        float w = Math.Abs(dx), h = Math.Abs(dy);
        if (_cropAspect > 0)
        {
            if (w / _cropAspect >= h) h = w / _cropAspect; else w = h * _cropAspect;
        }
        float maxW = sx > 0 ? W - anchor.X : anchor.X, maxH = sy > 0 ? H - anchor.Y : anchor.Y;
        if (w > maxW) { w = maxW; if (_cropAspect > 0) h = w / _cropAspect; }
        if (h > maxH) { h = maxH; if (_cropAspect > 0) w = h * _cropAspect; }
        w = Math.Max(1, w);
        h = Math.Max(1, h);
        return new RectangleF(sx > 0 ? anchor.X : anchor.X - w, sy > 0 ? anchor.Y : anchor.Y - h, w, h);
    }

    private RectangleF DragRect(PointF p)
    {
        float W = _image!.Width, H = _image.Height;
        var r = _dragStartRect;
        const float min = 4;
        p = new PointF(Math.Clamp(p.X, 0, W), Math.Clamp(p.Y, 0, H));

        switch (_dragHit)
        {
            case Hit.Move:
            {
                float x = Math.Clamp(r.X + p.X - _dragStart.X, 0, W - r.Width);
                float y = Math.Clamp(r.Y + p.Y - _dragStart.Y, 0, H - r.Height);
                return new RectangleF(x, y, r.Width, r.Height);
            }
            case Hit.New: return CornerRect(_dragStart, p);
            case Hit.NW: return CornerRect(new PointF(r.Right, r.Bottom), p);
            case Hit.NE: return CornerRect(new PointF(r.Left, r.Bottom), p);
            case Hit.SW: return CornerRect(new PointF(r.Right, r.Top), p);
            case Hit.SE: return CornerRect(new PointF(r.Left, r.Top), p);
        }

        // Edge drags.
        float l = r.Left, t = r.Top, rt = r.Right, b = r.Bottom;
        switch (_dragHit)
        {
            case Hit.E: rt = Math.Max(p.X, l + min); break;
            case Hit.W: l = Math.Min(p.X, rt - min); break;
            case Hit.S: b = Math.Max(p.Y, t + min); break;
            case Hit.N: t = Math.Min(p.Y, b - min); break;
        }
        if (_cropAspect <= 0) return RectangleF.FromLTRB(l, t, rt, b);

        if (_dragHit is Hit.E or Hit.W)
        {
            float w = rt - l, h = w / _cropAspect;
            if (h > H) { h = H; w = h * _cropAspect; if (_dragHit == Hit.E) rt = l + w; else l = rt - w; }
            float top = Math.Clamp(r.Top + r.Height / 2 - h / 2, 0, H - h);
            return new RectangleF(l, top, w, h);
        }
        else
        {
            float h = b - t, w = h * _cropAspect;
            if (w > W) { w = W; h = w / _cropAspect; if (_dragHit == Hit.S) b = t + h; else t = b - h; }
            float left = Math.Clamp(r.Left + r.Width / 2 - w / 2, 0, W - w);
            return new RectangleF(left, t, w, h);
        }
    }

    // ---------- Overlay placement ----------

    /// <summary>True while an overlay picture is being placed over the image.</summary>
    public bool OverlayMode => _overlay != null;

    /// <summary>Where the overlay will go, in image pixels. It keeps its shape; it may reach past the edges.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public RectangleF OverlayRect
    {
        get => _overlayRect;
        set
        {
            if (_overlay == null) return;
            _overlayRect = ConstrainOverlay(value);
            Invalidate();
            OverlayChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Starts placing <paramref name="overlay"/> (the caller keeps ownership). It starts centred,
    /// at its own size or smaller so that it covers no more than half the picture.
    /// </summary>
    public void BeginOverlay(Bitmap overlay)
    {
        EndOverlay();
        if (_image == null) return;
        if (_cropMode) CropMode = false;
        _overlay = overlay;
        _overlayPreview = MakeOverlayPreview(overlay);

        // Start in the middle of the part of the picture on screen (all of it unless zoomed in).
        var view = VisibleImageArea();
        float W = view.Width, H = view.Height;
        float scale = Math.Min(1f, Math.Min(W * 0.5f / overlay.Width, H * 0.5f / overlay.Height));
        float w = overlay.Width * scale, h = overlay.Height * scale;
        OverlayRect = new RectangleF(view.X + (W - w) / 2, view.Y + (H - h) / 2, w, h);
    }

    /// <summary>
    /// Swaps in a new overlay picture (e.g. re-drawn text) at <paramref name="area"/>, staying in overlay mode.
    /// The caller keeps ownership of both the old and the new bitmap.
    /// </summary>
    public void ReplaceOverlay(Bitmap overlay, RectangleF area)
    {
        if (_overlay == null) return;
        _overlay = overlay;
        var old = _overlayPreview;
        _overlayPreview = MakeOverlayPreview(overlay);
        old?.Dispose();
        OverlayRect = area;
    }

    /// <summary>A smaller copy of the overlay for quick drawing while dragging.</summary>
    private static Bitmap MakeOverlayPreview(Bitmap overlay)
    {
        float pScale = Math.Min(1f, 1600f / Math.Max(overlay.Width, overlay.Height));
        int pw = Math.Max(1, (int)(overlay.Width * pScale)), ph = Math.Max(1, (int)(overlay.Height * pScale));
        var preview = new Bitmap(pw, ph, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(preview);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        using var attrs = new ImageAttributes();
        attrs.SetWrapMode(WrapMode.TileFlipXY);
        g.DrawImage(overlay, new Rectangle(0, 0, pw, ph), 0, 0, overlay.Width, overlay.Height, GraphicsUnit.Pixel, attrs);
        return preview;
    }

    public void EndOverlay()
    {
        if (_overlay == null) return;
        _overlay = null;
        _overlayPreview?.Dispose();
        _overlayPreview = null;
        _overlayHit = OverlayHit.None;
        Cursor = Cursors.Default;
        Invalidate();
    }

    /// <summary>Moves the overlay by whole image pixels (arrow keys).</summary>
    public void NudgeOverlay(int dx, int dy)
    {
        if (_overlay != null) OverlayRect = new RectangleF(_overlayRect.X + dx, _overlayRect.Y + dy, _overlayRect.Width, _overlayRect.Height);
    }

    /// <summary>Resizes the overlay about its centre, keeping its shape. <paramref name="width"/> in image pixels.</summary>
    public void SetOverlayWidth(float width)
    {
        if (_overlay == null) return;
        float h = width * _overlay.Height / _overlay.Width;
        var c = new PointF(_overlayRect.X + _overlayRect.Width / 2, _overlayRect.Y + _overlayRect.Height / 2);
        OverlayRect = new RectangleF(c.X - width / 2, c.Y - h / 2, width, h);
    }

    public void CentreOverlay()
    {
        if (_overlay == null || _image == null) return;
        OverlayRect = new RectangleF((_image.Width - _overlayRect.Width) / 2, (_image.Height - _overlayRect.Height) / 2,
            _overlayRect.Width, _overlayRect.Height);
    }

    /// <summary>Keeps the overlay's shape, a sensible size, and at least part of it over the picture.</summary>
    private RectangleF ConstrainOverlay(RectangleF r)
    {
        if (_overlay == null || _image == null) return r;
        float aspect = (float)_overlay.Width / _overlay.Height;
        float maxW = Math.Max(_image.Width, _image.Height) * 4f;
        float w = Math.Clamp(r.Width, Math.Max(4f, 4f * aspect), Math.Max(maxW, 4f));
        float h = w / aspect;
        float keepX = Math.Min(16, w), keepY = Math.Min(16, h);
        float x = Math.Clamp(r.X, keepX - w, _image.Width - keepX);
        float y = Math.Clamp(r.Y, keepY - h, _image.Height - keepY);
        return new RectangleF(x, y, w, h);
    }

    private void DrawOverlayPreview(Graphics g)
    {
        if (_overlay == null || _overlayPreview == null) return;
        var r = ToScreen(_overlayRect);
        g.InterpolationMode = InterpolationMode.Bilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        if (r.Width > _overlayPreview.Width * 1.2f)
        {
            // Zoomed in past the quick copy's detail: draw from the full-size overlay.
            using var attrs = new ImageAttributes();
            attrs.SetWrapMode(WrapMode.TileFlipXY);
            var dest = new[] { r.Location, new PointF(r.Right, r.Top), new PointF(r.Left, r.Bottom) };
            lock (_overlay) g.DrawImage(_overlay, dest, new RectangleF(0, 0, _overlay.Width, _overlay.Height), GraphicsUnit.Pixel, attrs);
        }
        else g.DrawImage(_overlayPreview, r);

        g.SmoothingMode = SmoothingMode.None;
        using (var dark = new Pen(Color.FromArgb(160, 0, 0, 0), 1))
        using (var dash = new Pen(Color.White, 1) { DashStyle = DashStyle.Dash })
        {
            g.DrawRectangle(dark, r.X, r.Y, r.Width, r.Height);
            g.DrawRectangle(dash, r.X, r.Y, r.Width, r.Height);
        }
        int hs = LogicalToDeviceUnits(9);
        foreach (var p in OverlayCorners(r))
        {
            var hr = new RectangleF(p.X - hs / 2f, p.Y - hs / 2f, hs, hs);
            g.FillRectangle(Brushes.White, hr);
            g.DrawRectangle(Pens.Black, hr.X, hr.Y, hr.Width, hr.Height);
        }

        var label = $"{(int)Math.Round(_overlayRect.Width)} × {(int)Math.Round(_overlayRect.Height)}";
        var ts = TextRenderer.MeasureText(label, Font);
        var lr = new Rectangle((int)r.X + 4, (int)r.Bottom + 6, ts.Width + 8, ts.Height + 4);
        using (var bg = new SolidBrush(Color.FromArgb(170, 0, 0, 0))) g.FillRectangle(bg, lr);
        TextRenderer.DrawText(g, label, Font, lr, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    // Order matches OverlayHit.NW, NE, SW, SE.
    private static PointF[] OverlayCorners(RectangleF r) =>
        [new(r.Left, r.Top), new(r.Right, r.Top), new(r.Left, r.Bottom), new(r.Right, r.Bottom)];

    private OverlayHit OverlayHitTest(Point p)
    {
        var r = ToScreen(_overlayRect);
        float t = LogicalToDeviceUnits(9);
        var corners = OverlayCorners(r);
        for (int i = 0; i < corners.Length; i++)
            if (Math.Abs(p.X - corners[i].X) <= t && Math.Abs(p.Y - corners[i].Y) <= t)
                return OverlayHit.NW + i;
        return r.Contains(p) ? OverlayHit.Move : OverlayHit.None;
    }

    private RectangleF DragOverlay(PointF p)
    {
        var r = _overlayDragRect;
        if (_overlayHit == OverlayHit.Move)
            return new RectangleF(r.X + p.X - _overlayDragStart.X, r.Y + p.Y - _overlayDragStart.Y, r.Width, r.Height);

        // Resize from a corner: the opposite corner stays put and the shape is kept.
        var anchor = _overlayHit switch
        {
            OverlayHit.NW => new PointF(r.Right, r.Bottom),
            OverlayHit.NE => new PointF(r.Left, r.Bottom),
            OverlayHit.SW => new PointF(r.Right, r.Top),
            _ => new PointF(r.Left, r.Top),
        };
        float aspect = r.Width / r.Height;
        int sx = _overlayHit is OverlayHit.NE or OverlayHit.SE ? 1 : -1;
        int sy = _overlayHit is OverlayHit.SW or OverlayHit.SE ? 1 : -1;
        float w = Math.Max(Math.Max(0, (p.X - anchor.X) * sx), Math.Max(0, (p.Y - anchor.Y) * sy) * aspect);
        w = Math.Max(4, w);
        float h = w / aspect;
        return new RectangleF(sx > 0 ? anchor.X : anchor.X - w, sy > 0 ? anchor.Y : anchor.Y - h, w, h);
    }

    // ---------- Mouse ----------

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (_image == null) return;

        if (_cropMode && e.Button == MouseButtons.Left)
        {
            _dragHit = HitTest(e.Location);
            _dragStart = ToImage(e.Location);
            _dragStart = new PointF(Math.Clamp(_dragStart.X, 0, _image.Width), Math.Clamp(_dragStart.Y, 0, _image.Height));
            _dragStartRect = _crop;
            Capture = true;
            return;
        }

        if (_overlay != null && e.Button == MouseButtons.Left)
        {
            _overlayHit = OverlayHitTest(e.Location);
            if (_overlayHit != OverlayHit.None)
            {
                _overlayDragStart = ToImage(e.Location);
                _overlayDragRect = _overlayRect;
                Capture = true;
                return;
            }
        }

        if (e.Button is MouseButtons.Left or MouseButtons.Middle or MouseButtons.Right)
        {
            _panning = true;
            _panStart = e.Location;
            _panOrigin = _origin;
            Cursor = Cursors.SizeAll;
            Capture = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_image == null) return;

        if (_panning)
        {
            _origin = new PointF(_panOrigin.X + e.X - _panStart.X, _panOrigin.Y + e.Y - _panStart.Y);
            ClampOrigin();
            Invalidate();
            return;
        }

        if (_cropMode)
        {
            if (_dragHit != Hit.None)
            {
                _crop = DragRect(ToImage(e.Location));
                Invalidate();
                CropChanged?.Invoke(this, EventArgs.Empty);
            }
            else Cursor = CursorFor(HitTest(e.Location));
        }

        if (_overlay != null)
        {
            if (_overlayHit != OverlayHit.None) OverlayRect = DragOverlay(ToImage(e.Location));
            else Cursor = OverlayHitTest(e.Location) switch
            {
                OverlayHit.NW or OverlayHit.SE => Cursors.SizeNWSE,
                OverlayHit.NE or OverlayHit.SW => Cursors.SizeNESW,
                OverlayHit.Move => Cursors.SizeAll,
                _ => Cursors.Default,
            };
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _dragHit = Hit.None;
        _overlayHit = OverlayHit.None;
        if (_panning)
        {
            _panning = false;
            Cursor = Cursors.Default;
        }
        Capture = false;
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (_image == null || _cropMode) return;
        if (_overlay != null && OverlayHitTest(e.Location) != OverlayHit.None) return;
        if (_fit || _zoom < 1) ZoomAt(1, e.Location);
        else FitToWindow();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_image == null) return;
        float factor = MathF.Pow(1.25f, e.Delta / 120f);
        ZoomAt(_zoom * factor, e.Location);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cacheTimer.Dispose();
            _cache?.Dispose();
            _overlayPreview?.Dispose();
            _attrs.Dispose();
        }
        base.Dispose(disposing);
    }
}
