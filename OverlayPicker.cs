using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace ImageEdit;

/// <summary>A transparent picture that can be placed over another one.</summary>
/// <param name="Name">File name shown to the user.</param>
/// <param name="FromCarousel">True for a picture in the carousel; false for one imported earlier from a file.</param>
/// <param name="Preview">The picture as it looks now (used for the thumbnail).</param>
/// <param name="Adjustment">Colour adjustments to show on the thumbnail, if any.</param>
public sealed record OverlayChoice(string Name, bool FromCarousel, Bitmap Preview, Adjustment? Adjustment);

/// <summary>Lets the user pick one of the transparent pictures that are already loaded.</summary>
public sealed class OverlayPicker : Form
{
    private const int ThumbSize = 128;
    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill,
        View = View.LargeIcon,
        MultiSelect = false,
        HideSelection = false,
    };
    private readonly ImageList _thumbs = new() { ColorDepth = ColorDepth.Depth32Bit };
    private readonly Button _ok = new() { Text = "Place over picture", AutoSize = true, DialogResult = DialogResult.OK, Enabled = false };

    /// <summary>Index into the choices passed in, or -1.</summary>
    public int SelectedIndex => _list.SelectedItems.Count == 1 ? (int)_list.SelectedItems[0].Tag! : -1;

    public OverlayPicker(IReadOnlyList<OverlayChoice> choices)
    {
        Text = "Choose a transparent picture";
        Font = new Font("Segoe UI", 9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(720, 520);
        MinimumSize = new Size(420, 320);
        ShowInTaskbar = false;
        MinimizeBox = false;

        _thumbs.ImageSize = new Size(ThumbSize, ThumbSize);
        _list.LargeImageList = _thumbs;
        var carousel = new ListViewGroup("Pictures in the carousel");
        var imported = new ListViewGroup("Imported from files earlier");
        _list.Groups.AddRange([carousel, imported]);

        for (int i = 0; i < choices.Count; i++)
        {
            var c = choices[i];
            _thumbs.Images.Add(MakeThumb(c.Preview, c.Adjustment));
            _list.Items.Add(new ListViewItem(c.Name, i) { Tag = i, Group = c.FromCarousel ? carousel : imported, ToolTipText = c.Name });
        }
        _list.ShowItemToolTips = true;
        _list.SelectedIndexChanged += (_, _) => _ok.Enabled = SelectedIndex >= 0;
        _list.ItemActivate += (_, _) => { if (SelectedIndex >= 0) { DialogResult = DialogResult.OK; Close(); } };
        if (_list.Items.Count > 0) _list.Items[0].Selected = true;

        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var note = new Label
        {
            Text = "Pick the picture to place over the current one, then move and resize it.",
            AutoSize = true,
            Margin = new Padding(0, 8, 12, 0),
        };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
        bottom.Controls.AddRange([cancel, _ok, note]);

        Controls.Add(_list);
        Controls.Add(bottom);
        AcceptButton = _ok;
        CancelButton = cancel;
    }

    /// <summary>Thumbnail, on a checkerboard so the transparent parts are easy to see (or on white).</summary>
    internal static Bitmap MakeThumb(Bitmap src, Adjustment? matrix, bool checkerboard = true)
    {
        var thumb = new Bitmap(ThumbSize, ThumbSize, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(thumb);
        using (var light = new SolidBrush(Color.White))
        using (var dark = new SolidBrush(checkerboard ? Color.FromArgb(214, 214, 214) : Color.White))
        {
            const int cell = 8;
            for (int y = 0; y < ThumbSize; y += cell)
                for (int x = 0; x < ThumbSize; x += cell)
                    g.FillRectangle(((x + y) / cell) % 2 == 0 ? light : dark, x, y, cell, cell);
        }
        float scale = Math.Min((float)ThumbSize / src.Width, (float)ThumbSize / src.Height);
        int w = Math.Max(1, (int)(src.Width * scale)), h = Math.Max(1, (int)(src.Height * scale));
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        using var attrs = new ImageAttributes();
        attrs.SetWrapMode(WrapMode.TileFlipXY);
        matrix?.ApplyTo(attrs);
        lock (src)
            g.DrawImage(src, new Rectangle((ThumbSize - w) / 2, (ThumbSize - h) / 2, w, h), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, attrs);
        return thumb;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _thumbs.Dispose();
        base.Dispose(disposing);
    }
}
