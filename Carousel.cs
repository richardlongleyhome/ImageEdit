using System.Drawing;
using System.Drawing.Drawing2D;

namespace ImageEdit;

/// <summary>
/// A horizontal strip of thumbnails for all loaded pictures. Each tile has a save button and a remove (✕)
/// button, and its name can be edited by double-clicking it.
/// </summary>
public sealed class Carousel : Control
{
    private static readonly Color Back = Color.FromArgb(28, 28, 28);
    private static readonly Color SlotBack = Color.FromArgb(45, 45, 45);
    private static readonly Color Accent = Color.FromArgb(0, 120, 215);
    private static readonly Color DirtyColor = Color.FromArgb(255, 160, 40);

    private enum Part { None, Tile, Name, Save, Remove }

    private readonly HScrollBar _scroll = new() { Dock = DockStyle.Bottom };
    private readonly ToolTip _toolTip = new();
    private readonly ContextMenuStrip _menu = new();
    private readonly TextBox _nameEditor = new() { Visible = false, BorderStyle = BorderStyle.FixedSingle, TextAlign = HorizontalAlignment.Center };
    private IReadOnlyList<ImageItem> _items = [];
    private int _selected = -1;
    private int _hover = -1;
    private Part _hoverPart;
    private int _menuIndex = -1;
    private int _editIndex = -1;

    /// <summary>Raised when the user clicks a thumbnail (left or right button).</summary>
    public event EventHandler<int>? ItemClicked;

    /// <summary>Raised when the user asks to remove a picture (✕ button or right-click menu).</summary>
    public event EventHandler<int>? RemoveRequested;

    /// <summary>Raised when the user clicks a tile's save button (or chooses Save from the right-click menu).</summary>
    public event EventHandler<int>? SaveRequested;

    /// <summary>Raised when the user finishes editing a tile's name (index, new name without extension).</summary>
    public event EventHandler<(int Index, string Name)>? RenameRequested;

    public Carousel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Back;
        ForeColor = Color.Gainsboro;
        Controls.Add(_scroll);
        Controls.Add(_nameEditor);
        _scroll.ValueChanged += (_, _) => { EndEdit(commit: true); Invalidate(); };

        _menu.Items.Add("Save", null, (_, _) => { if (ValidIndex(_menuIndex)) SaveRequested?.Invoke(this, _menuIndex); });
        _menu.Items.Add("Rename", null, (_, _) => { if (ValidIndex(_menuIndex)) BeginEdit(_menuIndex); });
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Remove from carousel", null, (_, _) => { if (ValidIndex(_menuIndex)) RemoveRequested?.Invoke(this, _menuIndex); });

        _nameEditor.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; EndEdit(commit: true); }
            else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; EndEdit(commit: false); }
        };
        _nameEditor.Leave += (_, _) => EndEdit(commit: true);
    }

    public int ThumbPixels => LogicalToDeviceUnits(120);
    private int SlotWidth => LogicalToDeviceUnits(150);
    private int ScrollX => _scroll.Visible ? _scroll.Value : 0;
    private int StripHeight => ClientSize.Height - (_scroll.Visible ? _scroll.Height : 0);
    private bool ValidIndex(int i) => i >= 0 && i < _items.Count;

    /// <summary>True while a name is being typed (the main window then leaves the keyboard alone).</summary>
    public bool IsEditingName => _editIndex >= 0;

    public void SetItems(IReadOnlyList<ImageItem> items)
    {
        EndEdit(commit: false);
        _items = items;
        UpdateScroll();
        Invalidate();
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int SelectedIndex
    {
        get => _selected;
        set
        {
            _selected = value;
            EnsureVisible(value);
            Invalidate();
        }
    }

    // ---------- Geometry ----------

    private Rectangle TileRect(int i)
    {
        int pad = LogicalToDeviceUnits(6);
        return new Rectangle(i * SlotWidth - ScrollX + pad / 2, pad / 2, SlotWidth - pad, StripHeight - pad);
    }

    private Rectangle NameRect(int i)
    {
        var box = TileRect(i);
        int lineH = Font.Height;
        return new Rectangle(box.X + 2, box.Bottom - 2 * lineH - LogicalToDeviceUnits(4), box.Width - 4, lineH + 2);
    }

    private Rectangle RemoveButtonRect(int i)
    {
        var box = TileRect(i);
        int size = LogicalToDeviceUnits(22), m = LogicalToDeviceUnits(3);
        return new Rectangle(box.Right - size - m, box.Y + m, size, size);
    }

    private Rectangle SaveButtonRect(int i)
    {
        var r = RemoveButtonRect(i);
        r.Offset(-(r.Width + LogicalToDeviceUnits(4)), 0);
        return r;
    }

    private bool ShowsSave(int i) => ValidIndex(i) && _items[i].IsLoaded && (i == _hover || _items[i].IsDirty);
    private bool ShowsRemove(int i) => ValidIndex(i) && i == _hover;

    private (int Index, Part Part) HitTest(Point p)
    {
        if (p.Y > StripHeight) return (-1, Part.None);
        int i = (p.X + ScrollX) / SlotWidth;
        if (!ValidIndex(i)) return (-1, Part.None);
        if (Enabled && ShowsRemove(i) && RemoveButtonRect(i).Contains(p)) return (i, Part.Remove);
        if (Enabled && ShowsSave(i) && SaveButtonRect(i).Contains(p)) return (i, Part.Save);
        if (NameRect(i).Contains(p)) return (i, Part.Name);
        return (i, Part.Tile);
    }

    // ---------- Scrolling ----------

    private void UpdateScroll()
    {
        int total = _items.Count * SlotWidth;
        bool need = total > ClientSize.Width && ClientSize.Width > 0;
        _scroll.Visible = need;
        if (!need) return;
        _scroll.Minimum = 0;
        _scroll.Maximum = total - 1;
        _scroll.LargeChange = Math.Max(1, ClientSize.Width);
        _scroll.SmallChange = SlotWidth;
        _scroll.Value = Math.Clamp(_scroll.Value, 0, MaxScroll);
    }

    private int MaxScroll => Math.Max(0, _scroll.Maximum - _scroll.LargeChange + 1);

    private void SetScroll(int value)
    {
        if (_scroll.Visible) _scroll.Value = Math.Clamp(value, 0, MaxScroll);
    }

    public void EnsureVisible(int index)
    {
        if (index < 0 || !_scroll.Visible) return;
        int left = index * SlotWidth, right = left + SlotWidth;
        if (left < ScrollX) SetScroll(left);
        else if (right > ScrollX + ClientSize.Width) SetScroll(right - ClientSize.Width);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        EndEdit(commit: true);
        UpdateScroll();
    }

    // ---------- Name editing ----------

    public void BeginEdit(int index)
    {
        if (!Enabled || !ValidIndex(index) || !_items[index].IsLoaded) return;
        EndEdit(commit: true);
        EnsureVisible(index);
        _editIndex = index;
        var item = _items[index];
        var r = NameRect(index);
        _nameEditor.Font = Font;
        _nameEditor.Bounds = new Rectangle(r.X, r.Y - 2, r.Width, _nameEditor.PreferredHeight);
        _nameEditor.Text = Path.GetFileNameWithoutExtension(item.TargetPath);
        _nameEditor.Visible = true;
        _nameEditor.Focus();
        _nameEditor.SelectAll();
        _toolTip.SetToolTip(_nameEditor, $"Type a new name and press Enter (Esc cancels). The extension {item.Extension} is kept. The picture is saved under the new name.");
    }

    private void EndEdit(bool commit)
    {
        if (_editIndex < 0) return;
        int index = _editIndex;
        _editIndex = -1; // first, so Leave doesn't re-enter
        var text = _nameEditor.Text.Trim();
        _nameEditor.Visible = false;
        if (commit && ValidIndex(index) &&
            !string.Equals(text, Path.GetFileNameWithoutExtension(_items[index].TargetPath), StringComparison.Ordinal))
        {
            // Raise after the current event finishes, so a message box can't fight the focus change.
            BeginInvoke(() => RenameRequested?.Invoke(this, (index, text)));
        }
        Invalidate();
    }

    // ---------- Painting ----------

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        if (_items.Count == 0)
        {
            TextRenderer.DrawText(g, "No pictures loaded. Use \"Add images...\" or \"Add folder...\", or drag pictures onto the window.",
                Font, new Rectangle(0, 0, ClientSize.Width, StripHeight), Color.Gray,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        int slot = SlotWidth, pad = LogicalToDeviceUnits(6), thumb = ThumbPixels;
        int lineH = Font.Height;
        int first = Math.Max(0, ScrollX / slot), last = Math.Min(_items.Count - 1, (ScrollX + ClientSize.Width) / slot);
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;

        for (int i = first; i <= last; i++)
        {
            var item = _items[i];
            var box = TileRect(i);
            using (var b = new SolidBrush(i == _hover && i != _selected ? Color.FromArgb(60, 60, 60) : SlotBack))
                g.FillRectangle(b, box);

            var nameRect = NameRect(i);
            var thumbArea = new Rectangle(box.X + (box.Width - thumb) / 2, box.Y + pad, thumb, Math.Max(10, nameRect.Top - box.Y - pad - 2));
            if (item.Thumbnail is { } t)
            {
                double s = Math.Min(1.0, Math.Min((double)thumbArea.Width / t.Width, (double)thumbArea.Height / t.Height));
                int w = (int)(t.Width * s), h = (int)(t.Height * s);
                g.DrawImage(t, thumbArea.X + (thumbArea.Width - w) / 2, thumbArea.Y + (thumbArea.Height - h) / 2, w, h);
            }
            else
            {
                TextRenderer.DrawText(g, "Loading...", Font, thumbArea, Color.Gray,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            if (i != _editIndex)
            {
                if (i == _hover && _hoverPart == Part.Name)
                    using (var nb = new SolidBrush(Color.FromArgb(75, 75, 75))) g.FillRectangle(nb, nameRect);
                var name = (item.IsDirty ? "● " : "") + item.DisplayName;
                TextRenderer.DrawText(g, name, Font, nameRect, item.IsDirty ? DirtyColor : ForeColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }

            var infoRect = new Rectangle(box.X + 2, nameRect.Bottom, box.Width - 4, lineH);
            var size = item.Size;
            TextRenderer.DrawText(g, $"{size.Width} × {size.Height}", Font, infoRect, Color.Gray,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis);

            if (i == _selected)
            {
                using var pen = new Pen(Accent, LogicalToDeviceUnits(3)) { Alignment = PenAlignment.Inset };
                g.DrawRectangle(pen, box);
            }

            if (Enabled && ShowsSave(i))
                DrawSaveButton(g, SaveButtonRect(i), item.IsDirty, i == _hover && _hoverPart == Part.Save);
            if (Enabled && ShowsRemove(i))
                DrawRemoveButton(g, RemoveButtonRect(i), _hoverPart == Part.Remove);
        }
    }

    private void DrawRemoveButton(Graphics g, Rectangle r, bool hot)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var b = new SolidBrush(hot ? Color.FromArgb(230, 196, 43, 28) : Color.FromArgb(210, 20, 20, 20)))
            g.FillEllipse(b, r);
        using (var p = new Pen(Color.White, LogicalToDeviceUnits(2)))
        {
            int inset = r.Width * 3 / 10;
            g.DrawLine(p, r.Left + inset, r.Top + inset, r.Right - inset, r.Bottom - inset);
            g.DrawLine(p, r.Right - inset, r.Top + inset, r.Left + inset, r.Bottom - inset);
        }
        g.SmoothingMode = SmoothingMode.None;
    }

    /// <summary>A small floppy-disk icon. Orange when the picture has unsaved changes.</summary>
    private void DrawSaveButton(Graphics g, Rectangle r, bool dirty, bool hot)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var fill = hot ? Color.FromArgb(240, 0, 120, 215) : dirty ? Color.FromArgb(230, 215, 120, 20) : Color.FromArgb(210, 20, 20, 20);
        using (var b = new SolidBrush(fill)) g.FillEllipse(b, r);

        float u = r.Width / 22f;
        var disk = new RectangleF(r.X + 6 * u, r.Y + 6 * u, 10 * u, 10 * u);
        using (var p = new Pen(Color.White, Math.Max(1f, 1.4f * u)))
        {
            g.DrawRectangle(p, disk.X, disk.Y, disk.Width, disk.Height);
            g.DrawRectangle(p, disk.X + 2.5f * u, disk.Y, 5 * u, 3.2f * u);           // shutter
            g.DrawRectangle(p, disk.X + 2 * u, disk.Y + 5.8f * u, 6 * u, 4.2f * u);   // label
        }
        g.SmoothingMode = SmoothingMode.None;
    }

    // ---------- Mouse ----------

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!Enabled) return;
        var (i, part) = HitTest(e.Location);
        if (i < 0) return;

        if (e.Button == MouseButtons.Left && part == Part.Remove) { RemoveRequested?.Invoke(this, i); return; }
        if (e.Button == MouseButtons.Left && part == Part.Save) { SaveRequested?.Invoke(this, i); return; }

        ItemClicked?.Invoke(this, i);
        if (e.Button == MouseButtons.Right)
        {
            _menuIndex = i;
            _menu.Items[0].Enabled = _items[i].IsLoaded && _items[i].IsDirty;
            _menu.Items[1].Enabled = _items[i].IsLoaded;
            _menu.Show(this, e.Location);
        }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left) return;
        var (i, part) = HitTest(e.Location);
        if (part == Part.Name) BeginEdit(i);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var (i, part) = HitTest(e.Location);
        if (i == _hover && part == _hoverPart) return;
        _hover = i;
        _hoverPart = part;
        _toolTip.SetToolTip(this, TipFor(i, part));
        Invalidate();
    }

    private string? TipFor(int i, Part part)
    {
        if (!ValidIndex(i)) return null;
        var item = _items[i];
        return part switch
        {
            Part.Remove => "Remove from carousel (the file is not deleted)",
            Part.Save => item.IsDirty ? "Save this picture" : "No unsaved changes",
            Part.Name => "Double-click to rename",
            _ => item.FilePath + (item.PendingName != null ? $"\nWill be renamed to: {item.DisplayName}" : "") +
                 "\nDouble-click the name to rename. Right-click for options.",
        };
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        _hoverPart = Part.None;
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        SetScroll(ScrollX - Math.Sign(e.Delta) * SlotWidth);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _toolTip.Dispose(); _menu.Dispose(); }
        base.Dispose(disposing);
    }
}
