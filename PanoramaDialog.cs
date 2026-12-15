using System.Drawing;
using System.Drawing.Imaging;

namespace ImageEdit;

/// <summary>A photo offered for a panorama: one in the carousel, or one uploaded from a file just for this.</summary>
public sealed class PanoramaSource : IDisposable
{
    private readonly Bitmap? _uploaded; // owned; null for carousel pictures

    private PanoramaSource(string name, string path, ImageItem? item, Bitmap? uploaded, PropertyItem[] properties)
    {
        Name = name;
        FilePath = path;
        Item = item;
        _uploaded = uploaded;
        Properties = properties;
    }

    public static PanoramaSource FromItem(ImageItem item) =>
        new(item.DisplayName, item.TargetPath, item, null, item.Properties);

    /// <summary>Loads a photo from a file (slow: decodes the whole picture).</summary>
    public static PanoramaSource FromFile(string path)
    {
        var (bmp, props) = ImageIO.Load(path);
        return new(Path.GetFileName(path), path, null, bmp, props);
    }

    public string Name { get; }
    /// <summary>Where the photo is (or will be, once saved under a new name).</summary>
    public string FilePath { get; }
    public ImageItem? Item { get; }
    public bool FromCarousel => Item != null;
    public PropertyItem[] Properties { get; }
    public Bitmap Pixels => Item?.Image ?? _uploaded!;
    public Adjustment? Adjustment => Item?.Adjustment;
    public string Folder => Path.GetDirectoryName(FilePath)!;
    public string BaseName => Path.GetFileNameWithoutExtension(FilePath);

    /// <summary>A copy as the photo looks now, unsaved edits included (24-bit). Safe on a background thread.</summary>
    public Bitmap RenderCopy() => MainForm.RenderForSave(Pixels, Adjustment, Item?.Sharpen ?? 0, png: false);

    public void Dispose() => _uploaded?.Dispose();
}

/// <summary>
/// Lets the user choose photos for a panorama (from the carousel, or uploaded from files) and put them
/// in order from left to right.
/// </summary>
public sealed class PanoramaDialog : Form
{
    private readonly List<PanoramaSource> _sources;
    private readonly List<PanoramaSource> _uploaded = [];
    private readonly List<int> _order = []; // indexes into _sources, left to right
    private readonly ImageList _thumbs = new() { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(128, 128) };

    private readonly ListView _available = NewList(multiSelect: true);
    private readonly ListView _chosen = NewList(multiSelect: false);
    private readonly ListViewGroup _carouselGroup = new("Pictures in the carousel");
    private readonly ListViewGroup _filesGroup = new("Uploaded from files");
    private readonly Button _add = new() { Text = "Add to panorama ↓", AutoSize = true, Enabled = false };
    private readonly Button _upload = new() { Text = "Upload photos...", AutoSize = true };
    private readonly Button _left = new() { Text = "◀ Move left", AutoSize = true, Enabled = false };
    private readonly Button _right = new() { Text = "Move right ▶", AutoSize = true, Enabled = false };
    private readonly Button _takeOut = new() { Text = "Take out ↑", AutoSize = true, Enabled = false };
    private readonly CheckBox _trim = new() { Text = "Trim the uneven edges", AutoSize = true, Checked = true, Margin = new Padding(0, 8, 16, 0) };
    private readonly Button _ok = new() { Text = "Make panorama", AutoSize = true, DialogResult = DialogResult.OK, Enabled = false };
    private readonly ToolTip _tip = new();

    /// <summary>The chosen photos, left to right.</summary>
    public IReadOnlyList<PanoramaSource> Ordered => _order.Select(i => _sources[i]).ToList();

    /// <summary>Photos loaded from files in this dialog. The caller must dispose them, whatever the result.</summary>
    public IReadOnlyList<PanoramaSource> Uploaded => _uploaded;

    public bool TrimEdges => _trim.Checked;

    /// <summary>The folder files were last uploaded from.</summary>
    public string? LastFolder { get; private set; }

    public PanoramaDialog(IReadOnlyList<PanoramaSource> carousel, string? lastFolder)
    {
        _sources = carousel.ToList();
        LastFolder = lastFolder;

        Text = "Make a panorama";
        Font = new Font("Segoe UI", 9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(900, 760);
        MinimumSize = new Size(600, 560);
        ShowInTaskbar = false;
        MinimizeBox = false;

        foreach (var s in _sources) _thumbs.Images.Add(OverlayPicker.MakeThumb(s.Pixels, s.Adjustment, checkerboard: false));
        _available.LargeImageList = _chosen.LargeImageList = _thumbs;
        _available.Groups.AddRange([_carouselGroup, _filesGroup]);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(10, 6, 10, 0) };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(Heading("1.  Choose the photos: double-click one, or select some and press \"Add to panorama\". " +
                                    "Photos that aren't in the carousel can be uploaded."), 0, 0);
        layout.Controls.Add(_available, 0, 1);
        layout.Controls.Add(Buttons(_add, _upload), 0, 2);
        layout.Controls.Add(Heading("2.  Put them in order from left to right: drag them, or use the arrow buttons."), 0, 3);
        layout.Controls.Add(_chosen, 0, 4);
        layout.Controls.Add(Buttons(_left, _right, _takeOut), 0, 5);

        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
        bottom.Controls.AddRange([cancel, _ok, _trim]);
        _tip.SetToolTip(_trim, "Joined photos are bent slightly to fit, which leaves wavy empty (black) areas round the edges. " +
                               "This cuts the panorama to the largest rectangle without them.");
        _tip.SetToolTip(_ok, "The panorama is added to the carousel as a new picture. The photos themselves are not changed.");

        Controls.Add(layout);
        Controls.Add(bottom);
        AcceptButton = _ok;
        CancelButton = cancel;

        _add.Click += (_, _) => AddSelected(insertAt: -1);
        _available.ItemActivate += (_, _) => AddSelected(insertAt: -1);
        _available.SelectedIndexChanged += (_, _) => _add.Enabled = _available.SelectedItems.Count > 0;
        _upload.Click += (_, _) => Upload();
        _left.Click += (_, _) => MoveSelected(-1);
        _right.Click += (_, _) => MoveSelected(+1);
        _takeOut.Click += (_, _) => TakeOut();
        _chosen.SelectedIndexChanged += (_, _) => UpdateButtons();
        _chosen.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) TakeOut(); };

        // Drag to reorder, or drag in from the list above.
        _available.ItemDrag += (_, _) => _available.DoDragDrop(_available, DragDropEffects.Move);
        _chosen.ItemDrag += (_, _) => _chosen.DoDragDrop(_chosen, DragDropEffects.Move);
        _chosen.AllowDrop = true;
        _chosen.DragEnter += (_, e) => e.Effect = DraggedFrom(e) != null ? DragDropEffects.Move : DragDropEffects.None;
        _chosen.DragOver += (_, e) => ShowInsertionMark(e);
        _chosen.DragLeave += (_, _) => _chosen.InsertionMark.Index = -1;
        _chosen.DragDrop += (_, e) => Drop(e);

        RefreshLists();
    }

    private static ListView NewList(bool multiSelect) => new()
    {
        Dock = DockStyle.Fill,
        View = View.LargeIcon,
        MultiSelect = multiSelect,
        HideSelection = false,
        ShowItemToolTips = true,
    };

    private static Label Heading(string text) => new()
    {
        Text = text,
        AutoSize = true,
        MaximumSize = new Size(860, 0),
        Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
        Margin = new Padding(0, 8, 0, 4),
    };

    private static FlowLayoutPanel Buttons(params Control[] buttons)
    {
        var row = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 0) };
        row.Controls.AddRange(buttons);
        return row;
    }

    /// <summary>Rebuilds both lists: photos not yet chosen above, chosen ones (numbered) below.</summary>
    private void RefreshLists(int selectChosen = -1)
    {
        var selected = _available.SelectedItems.Cast<ListViewItem>().Select(i => (int)i.Tag!).ToHashSet();
        _available.BeginUpdate();
        _available.Items.Clear();
        for (int i = 0; i < _sources.Count; i++)
        {
            if (_order.Contains(i)) continue;
            var s = _sources[i];
            _available.Items.Add(new ListViewItem(s.Name, i)
            {
                Tag = i,
                Group = s.FromCarousel ? _carouselGroup : _filesGroup,
                ToolTipText = s.FilePath,
                Selected = selected.Contains(i),
            });
        }
        _available.EndUpdate();

        _chosen.BeginUpdate();
        _chosen.Items.Clear();
        for (int n = 0; n < _order.Count; n++)
        {
            var s = _sources[_order[n]];
            _chosen.Items.Add(new ListViewItem($"{n + 1}. {s.Name}", _order[n]) { Tag = _order[n], ToolTipText = s.FilePath });
        }
        _chosen.EndUpdate();
        if (selectChosen >= 0 && selectChosen < _chosen.Items.Count)
        {
            _chosen.Items[selectChosen].Selected = _chosen.Items[selectChosen].Focused = true;
            _chosen.Items[selectChosen].EnsureVisible();
        }
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        int sel = ChosenIndex;
        _left.Enabled = sel > 0;
        _right.Enabled = sel >= 0 && sel < _order.Count - 1;
        _takeOut.Enabled = sel >= 0;
        _add.Enabled = _available.SelectedItems.Count > 0;
        _ok.Enabled = _order.Count >= 2;
        _tip.SetToolTip(_ok, _order.Count >= 2
            ? "The panorama is added to the carousel as a new picture. The photos themselves are not changed."
            : "Choose at least two photos.");
    }

    private int ChosenIndex => _chosen.SelectedIndices.Count == 1 ? _chosen.SelectedIndices[0] : -1;

    /// <summary>Adds the photos selected above to the panorama, at the end or at a position.</summary>
    private void AddSelected(int insertAt)
    {
        var picked = _available.SelectedItems.Cast<ListViewItem>().Select(i => (int)i.Tag!).Order().ToList();
        if (picked.Count == 0) return;
        if (insertAt < 0 || insertAt > _order.Count) insertAt = _order.Count;
        _order.InsertRange(insertAt, picked);
        RefreshLists(selectChosen: insertAt + picked.Count - 1);
    }

    private void MoveSelected(int step)
    {
        int i = ChosenIndex, j = i + step;
        if (i < 0 || j < 0 || j >= _order.Count) return;
        (_order[i], _order[j]) = (_order[j], _order[i]);
        RefreshLists(selectChosen: j);
        _chosen.Focus();
    }

    private void TakeOut()
    {
        int i = ChosenIndex;
        if (i < 0) return;
        _order.RemoveAt(i);
        RefreshLists(selectChosen: Math.Min(i, _order.Count - 1));
    }

    private void Upload()
    {
        using var dlg = new OpenFileDialog { Title = "Upload photos for the panorama", Filter = ImageIO.OpenFilter, Multiselect = true };
        if (LastFolder != null) dlg.InitialDirectory = LastFolder;
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.FileNames.Length == 0) return;
        LastFolder = Path.GetDirectoryName(dlg.FileNames[0]);

        var failed = new List<string>();
        int firstNew = _order.Count;
        Cursor = Cursors.WaitCursor;
        try
        {
            foreach (var path in dlg.FileNames.Select(Path.GetFullPath).Order(StringComparer.OrdinalIgnoreCase))
            {
                // A photo that is already offered (in the carousel, or uploaded before) is used as it is.
                int index = _sources.FindIndex(s => string.Equals(s.FilePath, path, StringComparison.OrdinalIgnoreCase) ||
                                                    (s.Item != null && string.Equals(s.Item.FilePath, path, StringComparison.OrdinalIgnoreCase)));
                if (index < 0)
                {
                    PanoramaSource source;
                    try { source = PanoramaSource.FromFile(path); }
                    catch (Exception ex)
                    {
                        failed.Add($"{Path.GetFileName(path)}: {(ex is OutOfMemoryException ? "not enough memory, or the file is damaged" : ex.Message)}");
                        continue;
                    }
                    _uploaded.Add(source);
                    _sources.Add(source);
                    _thumbs.Images.Add(OverlayPicker.MakeThumb(source.Pixels, null, checkerboard: false));
                    index = _sources.Count - 1;
                }
                if (!_order.Contains(index)) _order.Add(index); // uploaded photos go straight into the panorama
            }
        }
        finally { Cursor = Cursors.Default; }

        RefreshLists(selectChosen: _order.Count > firstNew ? _order.Count - 1 : -1);
        if (failed.Count > 0)
            MessageBox.Show(this, "These photos could not be opened:\n\n" + string.Join("\n", failed), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    // ---------- Drag and drop ----------

    private ListView? DraggedFrom(DragEventArgs e) =>
        e.Data?.GetData(typeof(ListView)) is ListView lv && (lv == _available || lv == _chosen) ? lv : null;

    /// <summary>Where a dragged photo would go: an index in the chosen list (0 = far left).</summary>
    private int DropIndex(DragEventArgs e)
    {
        if (_chosen.Items.Count == 0) return 0;
        var pt = _chosen.PointToClient(new Point(e.X, e.Y));
        int nearest = _chosen.InsertionMark.NearestIndex(pt);
        if (nearest < 0) return _chosen.Items.Count;
        var r = _chosen.GetItemRect(nearest);
        return pt.X > r.Left + r.Width / 2 ? nearest + 1 : nearest;
    }

    private void ShowInsertionMark(DragEventArgs e)
    {
        if (DraggedFrom(e) == null) { e.Effect = DragDropEffects.None; return; }
        e.Effect = DragDropEffects.Move;
        int at = DropIndex(e);
        if (_chosen.Items.Count == 0) { _chosen.InsertionMark.Index = -1; return; }
        bool after = at >= _chosen.Items.Count;
        _chosen.InsertionMark.AppearsAfterItem = after;
        _chosen.InsertionMark.Index = after ? _chosen.Items.Count - 1 : at;
    }

    private void Drop(DragEventArgs e)
    {
        var from = DraggedFrom(e);
        int at = DropIndex(e);
        _chosen.InsertionMark.Index = -1;
        if (from == _available)
        {
            AddSelected(at);
        }
        else if (from == _chosen && ChosenIndex is int i and >= 0)
        {
            int photo = _order[i];
            _order.RemoveAt(i);
            if (at > i) at--;
            _order.Insert(at, photo);
            RefreshLists(selectChosen: at);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _thumbs.Dispose();
            _tip.Dispose();
        }
        base.Dispose(disposing);
    }
}
