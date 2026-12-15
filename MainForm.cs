using System.Drawing;

namespace ImageEdit;

public sealed class MainForm : Form
{
    private const string AppName = "ImageEdit";
    private const int MaxPixels = 30000;
    private const long WorkingReserve = 256L << 20; // headroom for editing, undo and display
    private const double UsableShareOfFree = 0.9; // Windows can also page out idle programs, so most free memory is usable
    private const double ShareOfRamForPictures = 0.6; // pictures may use up to 60% of all RAM before a warning
    private const long CommitReserve = 512L << 20; // keep clear of Windows truly running out of memory
    private const double SuggestedShareOfMaximum = 0.8; // suggested number leaves 20% to spare

    private readonly List<ImageItem> _items = [];
    private int _current = -1;
    private bool _busy, _updatingUi, _fullScreen, _closeConfirmed;
    private string? _lastFolder;
    private string _lastRenameAll = "";
    private readonly CancellationTokenSource _loadCts = new();
    private int _loadPending, _loadTotal;
    private readonly List<string> _loadFailures = [];
    private readonly HashSet<ImageItem> _thumbsToRefresh = [];

    private ImageItem? Current => _current >= 0 && _current < _items.Count ? _items[_current] : null;

    // ---------- Main areas ----------
    private readonly ImageViewer _viewer = new() { Dock = DockStyle.Fill };
    private readonly Carousel _carousel = new() { Dock = DockStyle.Bottom, Height = 175 };
    private readonly StableScrollPanel _side = new() { Dock = DockStyle.Right, Width = 365, AutoScroll = true, Padding = new Padding(12, 4, 4, 8) };

    private readonly ToolStrip _tools = new() { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(6, 3, 6, 3) };
    private readonly StatusStrip _statusStrip = new();
    private readonly ToolStripStatusLabel _statusText = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripProgressBar _statusProgress = new() { Visible = false, Size = new Size(220, 16) };
    private readonly ToolStripStatusLabel _memoryText = new();
    private readonly ToolTip _tip = new() { AutoPopDelay = 15000 };

    // ---------- Toolbar ----------
    private readonly ToolStripButton _addFilesBtn = new("Add images...") { ToolTipText = "Add JPG/PNG pictures to the carousel (Ctrl+O)" };
    private readonly ToolStripButton _addFolderBtn = new("Add folder...") { ToolTipText = "Add every JPG/PNG picture in a folder" };
    private readonly ToolStripButton _removeBtn = new("Remove from carousel") { ToolTipText = "Remove the selected picture from the carousel (Delete). The file is not deleted." };
    private readonly ToolStripButton _clearBtn = new("Remove all") { ToolTipText = "Remove all pictures from the carousel. Files are not deleted." };
    private readonly ToolStripDropDownButton _saveMenu = new("Save") { ToolTipText = "Save the current picture or all pictures" };
    private readonly ToolStripMenuItem _saveCurrentItem = new("Save Current Image") { ShortcutKeyDisplayString = "Ctrl+S" };
    private readonly ToolStripMenuItem _saveAllItem = new("Save All") { ShortcutKeyDisplayString = "Ctrl+Shift+S" };
    private readonly ToolStripButton _renameAll = new("Rename all...") { ToolTipText = "Rename all pictures to \"name (1)\", \"name (2)\"... in carousel order, and save them" };
    private readonly ToolStripButton _undoBtn = new("Undo") { ToolTipText = $"Undo the last change to this picture (Ctrl+Z). Up to {ImageItem.MaxUndo} steps; history is cleared when you move to another picture." };
    private readonly ToolStripButton _revertBtn = new("Revert") { ToolTipText = "Discard all unsaved changes to this picture and reload it from disk" };
    private readonly ToolStripButton _prevBtn = new("◀ Previous") { ToolTipText = "Previous picture (Left arrow)" };
    private readonly ToolStripButton _nextBtn = new("Next ▶") { ToolTipText = "Next picture (Right arrow)" };
    private readonly ToolStripButton _zoomOutBtn = new("Zoom −") { ToolTipText = "Zoom out (-, or mouse wheel)" };
    private readonly ToolStripLabel _zoomLabel = new("") { AutoSize = false, Width = 60, TextAlign = ContentAlignment.MiddleCenter };
    private readonly ToolStripButton _zoomInBtn = new("Zoom +") { ToolTipText = "Zoom in (+, or mouse wheel)" };
    private readonly ToolStripButton _fitBtn = new("Fit") { ToolTipText = "Fit the picture to the window (0). Double-click the picture to toggle Fit / 100%." };
    private readonly ToolStripButton _actualBtn = new("100%") { ToolTipText = "Show at actual size (1)" };
    private readonly ToolStripButton _fullBtn = new("Full screen") { ToolTipText = "Toggle full screen (F11)" };

    // ---------- Side panel ----------
    private readonly Label _infoName = new() { AutoSize = true, Font = new Font("Segoe UI", 10.5f, FontStyle.Bold), MaximumSize = new Size(310, 0) };
    private readonly Label _infoDetails = new() { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(310, 0) };
    private readonly Label _infoStatus = new() { AutoSize = true, ForeColor = Color.FromArgb(200, 100, 0), MaximumSize = new Size(310, 0) };

    private readonly Button _rotate = Btn("Rotate 90° ↻");
    private readonly Button _flipH = Btn("Flip horizontal");
    private readonly Button _flipV = Btn("Flip vertical");

    private readonly Button _autoLevel = Btn("Auto level");
    private readonly SnapUpDown _angle = new() { Minimum = -45, Maximum = 45, Increment = 0.5m, DecimalPlaces = 1, Width = 70, TextAlign = HorizontalAlignment.Right };
    private readonly Button _angleReset = Btn("Reset");
    private readonly CheckBox _cropCorners = new() { Text = "Crop to hide empty corners", AutoSize = true, Checked = true };
    private readonly System.Windows.Forms.Timer _straightenTimer = new() { Interval = 200 };

    private readonly Button _cropStart = Btn("Crop...");
    private readonly ComboBox _cropAspect = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
    private readonly Label _cropSize = Lbl("");
    private readonly Button _cropApply = Btn("Apply crop");
    private readonly Button _cropCancel = Btn("Cancel");
    private readonly FlowLayoutPanel _cropOptions = Col();

    // Overlays: transparent pictures placed over the current one.
    private sealed record ImportedOverlay(string Path, Bitmap Bitmap);
    private readonly List<ImportedOverlay> _importedOverlays = []; // imported from files this session
    private Bitmap? _placingOverlay; // copy being placed (owned here)
    private string _placingName = "";
    private readonly ToolStripButton _overlayStart = new("Add overlay...") { ToolTipText = "Place a picture with a transparent background (such as a logo or signature) over this picture" };
    // Shown below the toolbar only while an overlay is being placed.
    private readonly ToolStrip _overlayBar = new() { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(6, 3, 6, 3), Visible = false, BackColor = Color.FromArgb(255, 244, 214) };
    private readonly ToolStripLabel _overlayTitle = new() { Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };

    // Text: typed text placed like an overlay (move/resize), shown with its own bar while being placed.
    private TextStyle? _placingText;      // non-null while text is being placed
    private float _textBaseSize, _textBaseHeight; // font size and box height of the current preview picture
    private TextStyle? _lastText;         // remembered for next time (font, colour, style, size relative to the picture)
    private float _lastTextFraction = 0.06f;
    private readonly ToolStripButton _textStart = new("Add text...") { ToolTipText = "Type text and place it on the picture" };
    private readonly ToolStripButton _panoramaBtn = new("Panorama...")
    {
        ToolTipText = "Join overlapping photos into one wide picture. It is added to the carousel as a new picture; the photos are not changed.",
    };
    private readonly ToolStrip _textBar = new() { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(6, 3, 6, 3), Visible = false, BackColor = Color.FromArgb(255, 244, 214) };
    private readonly ToolStripTextBox _textInput = new() { AutoSize = false, Width = 220, ToolTipText = "The text to add" };
    private readonly ToolStripComboBox _textFont = new() { AutoSize = false, Width = 210, DropDownStyle = ComboBoxStyle.DropDownList, ToolTipText = "Font" };
    private readonly ToolStripComboBox _textSize = new() { AutoSize = false, Width = 70, ToolTipText = "Font size, in pixels of the picture. You can also drag a corner of the text." };
    private readonly ToolStripButton _textBold = new("B") { CheckOnClick = true, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), ToolTipText = "Bold" };
    private readonly ToolStripButton _textItalic = new("I") { CheckOnClick = true, Font = new Font("Segoe UI", 9.5f, FontStyle.Italic), ToolTipText = "Italic" };
    private readonly ToolStripButton _textUnderline = new("U") { CheckOnClick = true, Font = new Font("Segoe UI", 9.5f, FontStyle.Underline), ToolTipText = "Underline" };
    private readonly ToolStripButton _alignLeft = new() { ToolTipText = "Line up the lines on the left (for text on more than one line: Shift+Enter starts a new line)" };
    private readonly ToolStripButton _alignCentre = new() { ToolTipText = "Centre the lines" };
    private readonly ToolStripButton _alignRight = new() { ToolTipText = "Line up the lines on the right" };
    private readonly ToolStripDropDownButton _textOutline = new("Outline") { ToolTipText = "An outline around the letters, which helps text stand out on busy pictures" };
    private readonly ColourPalette _outlinePalette = new() { Selected = Color.Black };
    private static readonly (string Name, float Width)[] OutlineWidths = [("None", 0), ("Thin", 0.025f), ("Medium", 0.05f), ("Thick", 0.09f)];
    private readonly ToolStripDropDownButton _textColour = new("Colour") { ToolTipText = "Text colour" };
    private readonly ColourPalette _palette = new();
    private readonly ToolStripButton _textApply = new("Apply text") { ToolTipText = "Put the text into the picture (Enter). Undo removes it.", Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
    private readonly ToolStripButton _textCancel = new("Cancel") { ToolTipText = "Discard the text (Esc)" };
    private readonly NumericUpDown _overlaySize = new() { Minimum = 1, Maximum = 2000, Width = 70, TextAlign = HorizontalAlignment.Right };
    private readonly ToolStripLabel _overlayPixels = new("") { ForeColor = SystemColors.GrayText };
    private readonly ToolStripButton _overlayCentre = new("Centre") { ToolTipText = "Move the overlay to the middle of the picture" };
    private readonly ToolStripButton _overlayActual = new("Actual size") { ToolTipText = "Show the overlay at its own size (100%)" };
    private readonly ToolStripButton _overlayApply = new("Apply overlay") { ToolTipText = "Place the overlay into the picture (Enter). Undo removes it.", Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
    private readonly ToolStripButton _overlayCancel = new("Cancel") { ToolTipText = "Discard the overlay (Esc)" };

    // Both sliders run 0-100 % with 50 % meaning "unchanged".
    private readonly TrackBar _brightness = Slider();
    private readonly Label _brightnessValue = Lbl("50%");
    private readonly TrackBar _colour = Slider();
    private readonly Label _colourValue = Lbl("50%");
    private readonly CheckBox _bw = new() { Text = "Black && White", AutoSize = true };
    private readonly Button _autoCorrect = Btn("Auto correct");
    private readonly TrackBar _sharpen = Slider();
    private readonly Label _sharpenValue = Lbl("0");
    private readonly System.Windows.Forms.Timer _sharpenTimer = new() { Interval = 250 };
    // Sharpened copy of the current picture shown while Sharpen is above 0 (made in the background).
    private Bitmap? _sharpPreview;
    private ImageItem? _sharpPreviewItem;
    private Bitmap? _sharpPreviewSource;
    private int _sharpPreviewAmount, _sharpenJob;
    private readonly System.Windows.Forms.Timer _thumbTimer = new() { Interval = 400 };

    private readonly NumericUpDown _resizeW = Num();
    private readonly NumericUpDown _resizeH = Num();
    private readonly CheckBox _keepRatio = new() { Text = "Keep proportions", AutoSize = true, Checked = true };
    private readonly Button _resizeApply = Btn("Resize");
    private readonly TextBox _allLandscape = new() { Width = 70 };
    private readonly TextBox _allPortrait = new() { Width = 70 };
    private readonly Label _allNote = Note("");
    private FlowLayoutPanel _landscapeRow = null!, _portraitRow = null!; // shown only when such pictures are loaded
    private readonly Button _resizeAll = Btn("Resize all");

    private readonly List<Control> _editControls = [];

    public MainForm()
    {
        Text = AppName;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        Font = new Font("Segoe UI", 9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        MinimumSize = new Size(1000, 680);
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1400, 900);
        WindowState = FormWindowState.Maximized; // biggest possible viewing area
        KeyPreview = true;
        AllowDrop = true;

        BuildToolbar();
        BuildSidePanel();
        BuildLayout();
        WireEvents();
        ShowCurrent(resetView: true);
        SetStatus("Add pictures to begin: Add images... (Ctrl+O), Add folder..., or drag pictures onto the window.");
    }

    // =====================================================================
    // Layout
    // =====================================================================

    private static Button Btn(string text) => new() { Text = text, AutoSize = true, MinimumSize = new Size(0, 30), Margin = new Padding(0, 2, 6, 2) };
    private static Label Lbl(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 3, 4, 3) };
    private static TrackBar Slider() => new()
    {
        Minimum = 0, Maximum = 100, Value = 50, TickStyle = TickStyle.BottomRight, TickFrequency = 50,
        AutoSize = false, Width = 150, Height = 34, SmallChange = 1, LargeChange = 10, Margin = new Padding(0, 0, 6, 0),
    };
    private static NumericUpDown Num() => new() { Minimum = 1, Maximum = MaxPixels, Width = 80, TextAlign = HorizontalAlignment.Right };

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 2), FlowDirection = FlowDirection.LeftToRight };
        p.Controls.AddRange(controls);
        return p;
    }

    private static FlowLayoutPanel Col(params Control[] controls)
    {
        var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0), FlowDirection = FlowDirection.TopDown };
        p.Controls.AddRange(controls);
        return p;
    }

    private static Label Header(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
        ForeColor = Color.FromArgb(0, 90, 170),
        Margin = new Padding(0, 14, 0, 3),
    };

    private static Label Note(string text) => new()
    {
        Text = text,
        AutoSize = true,
        ForeColor = SystemColors.GrayText,
        MaximumSize = new Size(310, 0),
        Margin = new Padding(0, 4, 0, 2),
    };

    private void BuildToolbar()
    {
        _saveMenu.DropDownItems.AddRange([_saveCurrentItem, _saveAllItem]);
        _saveMenu.Font = new Font(_tools.Font, FontStyle.Bold);

        _tools.Items.AddRange(
        [
            _addFilesBtn, _addFolderBtn, _removeBtn, _clearBtn,
            new ToolStripSeparator(),
            _saveMenu, _renameAll,
            new ToolStripSeparator(),
            _overlayStart, _textStart, _panoramaBtn,
            new ToolStripSeparator(),
            _undoBtn, _revertBtn,
            new ToolStripSeparator(),
            _prevBtn, _nextBtn,
            new ToolStripSeparator(),
            _zoomOutBtn, _zoomLabel, _zoomInBtn, _fitBtn, _actualBtn,
        ]);
        _fullBtn.Alignment = ToolStripItemAlignment.Right;
        _tools.Items.Add(_fullBtn);

        _statusStrip.Items.AddRange([_statusText, _statusProgress, _memoryText]);
    }

    private void BuildSidePanel()
    {
        _cropAspect.Items.AddRange(["Free", "Original shape", "Square (1:1)", "4:3", "3:2", "16:9", "5:4"]);
        _cropAspect.SelectedIndex = 0;
        _cropOptions.Controls.AddRange(
        [
            Row(Lbl("Shape:"), _cropAspect, _cropSize),
            Row(_cropApply, _cropCancel),
            Note("Drag the box or its handles. Drag outside the box to draw a new one. Enter applies, Esc cancels."),
        ]);
        _cropOptions.Visible = false;

        FontList.Attach(_textFont.ComboBox);
        _textFont.DropDownWidth = 340;
        // Text box: Enter applies, Shift+Enter starts a new line; it grows to show up to 4 lines.
        _textInput.TextBox.Multiline = true;
        _textInput.TextBox.WordWrap = false;
        _textInput.Height = _textInput.TextBox.PreferredHeight;
        _alignLeft.Image = AlignIcon(StringAlignment.Near);
        _alignCentre.Image = AlignIcon(StringAlignment.Center);
        _alignRight.Image = AlignIcon(StringAlignment.Far);
        foreach (var (name, width) in OutlineWidths)
        {
            var w = width;
            var choice = new ToolStripMenuItem(name) { Tag = w };
            choice.Click += (_, _) => SetOutline(w, null);
            _textOutline.DropDownItems.Add(choice);
        }
        _textOutline.DropDownItems.Add(new ToolStripSeparator());
        _textOutline.DropDownItems.Add(new ToolStripLabel("Outline colour:") { ForeColor = SystemColors.GrayText });
        _textOutline.DropDownItems.Add(new ToolStripControlHost(_outlinePalette) { AutoSize = false, Size = _outlinePalette.Size, Margin = Padding.Empty, Padding = Padding.Empty });
        _textColour.DropDown = new ToolStripDropDown { Padding = Padding.Empty };
        _textColour.DropDown.Items.Add(new ToolStripControlHost(_palette) { AutoSize = false, Size = _palette.Size, Margin = Padding.Empty, Padding = Padding.Empty });
        _textBar.Items.AddRange(
        [
            new ToolStripLabel("Text:") { Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) }, _textInput,
            new ToolStripSeparator(),
            new ToolStripLabel("Font:"), _textFont,
            new ToolStripLabel("Size:"), _textSize, new ToolStripLabel("px"),
            _textBold, _textItalic, _textUnderline,
            new ToolStripSeparator(),
            _alignLeft, _alignCentre, _alignRight,
            new ToolStripSeparator(),
            _textColour, _textOutline,
            new ToolStripSeparator(),
            _textApply, _textCancel,
            new ToolStripSeparator(),
            new ToolStripLabel("Drag to move, drag a corner to resize.") { ForeColor = SystemColors.GrayText },
        ]);

        _overlayBar.Items.AddRange(
        [
            _overlayTitle,
            new ToolStripSeparator(),
            new ToolStripLabel("Size:"), new ToolStripControlHost(_overlaySize) { AutoSize = false, Width = 70 }, new ToolStripLabel("%"), _overlayPixels,
            new ToolStripSeparator(),
            _overlayCentre, _overlayActual,
            new ToolStripSeparator(),
            _overlayApply, _overlayCancel,
            new ToolStripSeparator(),
            new ToolStripLabel("Drag to move, drag a corner to resize (shape is kept). Arrow keys nudge (Shift: 10 px).") { ForeColor = SystemColors.GrayText },
        ]);

        var table = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1 };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        void Add(Control c) => table.Controls.Add(c);

        Add(_infoName);
        Add(_infoDetails);
        Add(_infoStatus);

        Add(Header("Rotate & Flip"));
        Add(Row(_rotate, _flipH, _flipV));

        Add(Header("Straighten"));
        Add(Row(_autoLevel, Lbl("Angle:"), _angle, Lbl("°"), _angleReset));
        Add(_cropCorners);

        Add(Header("Crop"));
        Add(_cropStart);
        Add(_cropOptions);


        Add(Header("Brightness & Colour"));
        Add(Row(
            Col(Row(Lbl("Brightness"), _brightnessValue), _brightness),
            Col(Row(Lbl("Colour"), _colourValue), _colour)));
        Add(Row(_autoCorrect, _bw));
        _sharpen.Value = 0;
        _sharpen.TickFrequency = 25;
        Add(Col(Row(Lbl("Sharpen"), _sharpenValue), _sharpen));

        Add(Header("Resize"));
        Add(Row(Lbl("This picture:"), _resizeW, Lbl("×"), _resizeH, Lbl("px")));
        Add(Row(_keepRatio, _resizeApply));
        Add(_allNote);
        Add(_landscapeRow = Row(Lbl("Landscape - new width:"), _allLandscape, Lbl("px")));
        Add(_portraitRow = Row(Lbl("Portrait - new height:"), _allPortrait, Lbl("px")));
        Add(_resizeAll);

        _side.Controls.Add(table);

        _editControls.AddRange(
        [
            _rotate, _flipH, _flipV,
            _autoLevel, _angle, _angleReset, _cropCorners,
            _cropStart, _brightness, _colour, _bw, _autoCorrect, _sharpen,
            _resizeW, _resizeH, _keepRatio, _resizeApply,
        ]);

        _tip.SetToolTip(_autoLevel, "Detect a tilted horizon or straight edges and level the picture automatically.");
        _tip.SetToolTip(_angle, "Rotation in degrees (−45 to 45). Positive = clockwise.\nThe arrows (or mouse wheel) move in exact ½° steps: 0, 0.5, 1, 1.5...");
        _tip.SetToolTip(_cropCorners, "On: trim the picture so no empty corners show.\nOff: keep everything and fill the corners white.");
        _tip.SetToolTip(_overlaySize, "Size of the overlay as a percentage of its own size. Its shape is always kept.");
        _tip.SetToolTip(_brightness, "50% = unchanged. Lower is darker, higher is brighter.");
        _tip.SetToolTip(_colour, "50% = unchanged. Lower is less colourful (0% = grey), higher is more colourful.");
        _tip.SetToolTip(_bw, "Make the picture straight black & white (greyscale).");
        _tip.SetToolTip(_sharpen, "Make edges crisper. 0 = none. It can make slightly soft pictures look clearer,\nbut cannot fix a badly out-of-focus or blurred picture. Best judged at 100% zoom.");
        _tip.SetToolTip(_autoCorrect, "Fix common problems automatically: too dark or too bright (under/over-exposed), flat or hazy contrast, and washed-out colours.\nClick again to remove the correction. The sliders still adjust on top of it.");
        _tip.SetToolTip(_allLandscape, $"Width in pixels (1-{MaxPixels}) for all landscape pictures. Height keeps the proportions.");
        _tip.SetToolTip(_allPortrait, $"Height in pixels (1-{MaxPixels}) for all portrait pictures. Width keeps the proportions.");
    }

    private void BuildLayout()
    {
        // Dock order: last added docks first.
        Controls.Add(_viewer);
        Controls.Add(_side);
        Controls.Add(_carousel);
        Controls.Add(_statusStrip);
        Controls.Add(_overlayBar); // just below the toolbar (the last one added sits at the very top)
        Controls.Add(_textBar);
        Controls.Add(_tools);

    }

    // =====================================================================
    // Events
    // =====================================================================

    private void WireEvents()
    {
        _addFilesBtn.Click += (_, _) => AddFilesDialog();
        _addFolderBtn.Click += (_, _) => AddFolderDialog();
        _removeBtn.Click += (_, _) => RemoveCurrent();
        _clearBtn.Click += (_, _) => RemoveAll();
        _saveCurrentItem.Click += async (_, _) => { if (Current != null) await SaveItemAsync(Current); };
        _saveAllItem.Click += async (_, _) => await SaveAllAsync();
        _undoBtn.Click += (_, _) => Undo();
        _revertBtn.Click += (_, _) => Revert();
        _prevBtn.Click += (_, _) => Navigate(_current - 1);
        _nextBtn.Click += (_, _) => Navigate(_current + 1);
        _zoomOutBtn.Click += (_, _) => _viewer.ZoomOut();
        _zoomInBtn.Click += (_, _) => _viewer.ZoomIn();
        _fitBtn.Click += (_, _) => _viewer.FitToWindow();
        _actualBtn.Click += (_, _) => _viewer.SetZoom(1);
        _fullBtn.Click += (_, _) => ToggleFullScreen();
        _panoramaBtn.Click += async (_, _) => await MakePanoramaAsync();

        _viewer.ZoomChanged += (_, _) => _zoomLabel.Text = _viewer.Image == null ? "" : $"{_viewer.Zoom * 100:0}%";
        _viewer.CropChanged += (_, _) => _cropSize.Text = _viewer.CropMode ? $"{_viewer.CropPixels.Width} × {_viewer.CropPixels.Height}" : "";
        _carousel.ItemClicked += (_, i) => Navigate(i);
        _carousel.RemoveRequested += (_, i) =>
        {
            Navigate(i);
            if (_current == i) RemoveCurrent();
        };
        _carousel.SaveRequested += async (_, i) => { if (i < _items.Count) await SaveItemAsync(_items[i]); };
        _carousel.RenameRequested += async (_, r) => { if (r.Index < _items.Count) await RenameAndSaveAsync(_items[r.Index], r.Name); };

        _rotate.Click += (_, _) => Geometry("Rotated 90° clockwise", b => ImageOps.RotateFlip(b, RotateFlipType.Rotate90FlipNone));
        _flipH.Click += (_, _) => Geometry("Flipped horizontally", b => ImageOps.RotateFlip(b, RotateFlipType.RotateNoneFlipX));
        _flipV.Click += (_, _) => Geometry("Flipped vertically", b => ImageOps.RotateFlip(b, RotateFlipType.RotateNoneFlipY));

        _autoLevel.Click += (_, _) => AutoLevel();
        _angle.ValueChanged += (_, _) => { if (!_updatingUi) { _straightenTimer.Stop(); _straightenTimer.Start(); } };
        _cropCorners.CheckedChanged += (_, _) => { if (!_updatingUi) { _straightenTimer.Stop(); _straightenTimer.Start(); } };
        _straightenTimer.Tick += (_, _) => { _straightenTimer.Stop(); ApplyStraighten(); };
        _angleReset.Click += (_, _) => _angle.Value = 0;

        _cropStart.Click += (_, _) => StartCrop();
        _cropApply.Click += (_, _) => ApplyCrop();
        _cropCancel.Click += (_, _) => CancelCrop();
        _cropAspect.SelectedIndexChanged += (_, _) => { if (_viewer.CropMode) _viewer.CropAspect = SelectedAspect(); };

        _overlayStart.Click += (_, _) => StartOverlay();
        _textStart.Click += (_, _) => StartText();
        _textApply.Click += (_, _) => ApplyOverlay();
        _textCancel.Click += (_, _) => CancelOverlay();
        _textInput.TextChanged += (_, _) =>
        {
            FitTextInputHeight();
            UpdateText(s => s with { Text = _textInput.Text });
        };
        _textInput.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            if (e.Shift) _textInput.TextBox.SelectedText = Environment.NewLine; // new line
            else ApplyOverlay();
        };
        _textUnderline.CheckedChanged += (_, _) => UpdateText(s => s with { Underline = _textUnderline.Checked });
        _alignLeft.Click += (_, _) => SetAlign(StringAlignment.Near);
        _alignCentre.Click += (_, _) => SetAlign(StringAlignment.Center);
        _alignRight.Click += (_, _) => SetAlign(StringAlignment.Far);
        _outlinePalette.ColourPicked += (_, c) => { _textOutline.DropDown.Close(); SetOutline(null, c); };
        _textFont.SelectedIndexChanged += (_, _) => UpdateText(s => s with { FontName = _textFont.SelectedItem as string ?? s.FontName });
        _textSize.TextChanged += (_, _) =>
        {
            if (float.TryParse(_textSize.Text, out var size) && size is >= 2 and <= 20000)
                UpdateText(s => s with { Size = size });
        };
        _textBold.CheckedChanged += (_, _) => UpdateText(s => s with { Bold = _textBold.Checked });
        _textItalic.CheckedChanged += (_, _) => UpdateText(s => s with { Italic = _textItalic.Checked });
        _palette.ColourPicked += (_, c) =>
        {
            _textColour.DropDown.Close();
            SetColourSwatch(c);
            UpdateText(s => s with { Colour = c });
        };
        _overlayApply.Click += (_, _) => ApplyOverlay();
        _overlayCancel.Click += (_, _) => CancelOverlay();
        _overlayCentre.Click += (_, _) => _viewer.CentreOverlay();
        _overlayActual.Click += (_, _) => { if (_placingOverlay != null) _viewer.SetOverlayWidth(_placingOverlay.Width); };
        _viewer.OverlayChanged += (_, _) => UpdateOverlaySizeUi();
        _overlaySize.ValueChanged += (_, _) =>
        {
            if (!_updatingUi && _placingOverlay != null)
                _viewer.SetOverlayWidth(_placingOverlay.Width * (float)_overlaySize.Value / 100f);
        };

        _brightness.ValueChanged += (_, _) => OnAdjustChanged();
        _colour.ValueChanged += (_, _) => OnAdjustChanged();
        _bw.CheckedChanged += (_, _) => OnAdjustChanged();
        _autoCorrect.Click += (_, _) => ToggleAutoCorrect();
        _sharpen.ValueChanged += (_, _) => OnSharpenChanged();
        _sharpenTimer.Tick += (_, _) => { _sharpenTimer.Stop(); StartSharpenPreview(); };
        _thumbTimer.Tick += (_, _) => RefreshPendingThumbnails();

        _resizeW.ValueChanged += (_, _) => LinkResize(widthChanged: true);
        _resizeH.ValueChanged += (_, _) => LinkResize(widthChanged: false);
        _resizeApply.Click += (_, _) => ResizeCurrent();
        _resizeAll.Click += async (_, _) => await ResizeAllAsync();
        _allLandscape.TextChanged += (_, _) => UpdateUiState();
        _allPortrait.TextChanged += (_, _) => UpdateUiState();

        _renameAll.Click += async (_, _) => await RenameAll();

        var memoryTimer = new System.Windows.Forms.Timer { Interval = 2000 };
        memoryTimer.Tick += (_, _) => UpdateMemoryText();
        memoryTimer.Start();
        UpdateMemoryText();

        foreach (var c in new Control[] { this, _viewer, _carousel })
        {
            c.AllowDrop = true;
            c.DragEnter += (_, e) => e.Effect = !_busy && e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
            c.DragDrop += (_, e) =>
            {
                if (_busy || e.Data?.GetData(DataFormats.FileDrop) is not string[] dropped) return;
                var paths = dropped.SelectMany(p => Directory.Exists(p) ? Directory.EnumerateFiles(p) : [p]);
                AddPaths(paths);
            };
        }

        FormClosing += OnFormClosing;
        FormClosed += (_, _) =>
        {
            _loadCts.Cancel();
            foreach (var item in _items) item.Dispose();
        };
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_carousel.IsEditingName) return base.ProcessCmdKey(ref msg, keyData); // Enter/Esc belong to the name box
        bool typing = IsTyping();
        switch (keyData)
        {
            case Keys.Control | Keys.O: if (!_busy) AddFilesDialog(); return true;
            case Keys.Control | Keys.S when _viewer.OverlayMode:
                SetStatus(_placingText != null ? "Apply the text (Enter) or cancel it (Esc) before saving." : "Apply the overlay (Enter) or cancel it (Esc) before saving.");
                return true;
            case Keys.Control | Keys.S: if (Current != null) _ = SaveItemAsync(Current); return true;
            case Keys.Control | Keys.Shift | Keys.S: _ = SaveAllAsync(); return true;
            case Keys.Control | Keys.Z when !typing: Undo(); return true;
            case Keys.F11: ToggleFullScreen(); return true;
            case Keys.Escape:
                if (_viewer.CropMode || _viewer.OverlayMode) CancelModes();
                else if (_fullScreen) ToggleFullScreen();
                return true;
            case Keys.Enter when _viewer.CropMode && !typing: ApplyCrop(); return true;
            case Keys.Enter when _viewer.OverlayMode && !typing: ApplyOverlay(); return true;
        }

        if (_viewer.OverlayMode && !typing)
        {
            int step = (keyData & Keys.Shift) != 0 ? 10 : 1;
            switch (keyData & ~Keys.Shift)
            {
                case Keys.Left: _viewer.NudgeOverlay(-step, 0); return true;
                case Keys.Right: _viewer.NudgeOverlay(step, 0); return true;
                case Keys.Up: _viewer.NudgeOverlay(0, -step); return true;
                case Keys.Down: _viewer.NudgeOverlay(0, step); return true;
            }
        }

        if (!typing && !_busy)
        {
            switch (keyData)
            {
                case Keys.Left or Keys.PageUp: Navigate(_current - 1); return true;
                case Keys.Right or Keys.PageDown: Navigate(_current + 1); return true;
                case Keys.Home: Navigate(0); return true;
                case Keys.End: Navigate(_items.Count - 1); return true;
                case Keys.Delete: RemoveCurrent(); return true;
                case Keys.Add or Keys.Oemplus: _viewer.ZoomIn(); return true;
                case Keys.Subtract or Keys.OemMinus: _viewer.ZoomOut(); return true;
                case Keys.D0 or Keys.NumPad0: _viewer.FitToWindow(); return true;
                case Keys.D1 or Keys.NumPad1: _viewer.SetZoom(1); return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>True when the keyboard focus is in a control that uses arrows/Delete itself.</summary>
    private bool IsTyping()
    {
        Control? c = ActiveControl;
        while (c is ContainerControl { ActiveControl: not null } cc && c is not NumericUpDown) c = cc.ActiveControl;
        return c is TextBoxBase or NumericUpDown or ComboBox or TrackBar || c?.Parent is NumericUpDown;
    }

    private void ToggleFullScreen()
    {
        _fullScreen = !_fullScreen;
        SuspendLayout();
        WindowState = FormWindowState.Normal; // needed so a borderless window covers the taskbar
        FormBorderStyle = _fullScreen ? FormBorderStyle.None : FormBorderStyle.Sizable;
        WindowState = FormWindowState.Maximized;
        ResumeLayout();
        _fullBtn.Checked = _fullScreen;
        SetStatus(_fullScreen ? "Full screen - press F11 or Esc to leave." : "");
    }

    // =====================================================================
    // Display
    // =====================================================================

    private void SetStatus(string text) => _statusText.Text = text;

    private void UpdateMemoryText() =>
        _memoryText.Text = $"Memory in use: {SystemMemory.Format(Environment.WorkingSet)}  ·  free: {SystemMemory.Format(SystemMemory.AvailableBytes)}";

    /// <summary>Refreshes the viewer and all controls for the selected picture.</summary>
    private void ShowCurrent(bool resetView)
    {
        var item = Current;
        _viewer.Message = item == null
            ? "No pictures loaded.\n\nClick \"Add images...\" or \"Add folder...\", or drag pictures here."
            : item.IsLoaded ? null : "Loading...";
        _viewer.SetAdjustment(item?.Adjustment);
        var shown = DisplayImage(item);
        _viewer.SetImage(shown, resetView);
        if (!ReferenceEquals(shown, _sharpPreview)) DropSharpPreview(); // out of date (other picture or pixels changed)
        _carousel.SelectedIndex = _current;

        _updatingUi = true;
        try
        {
            if (item is { IsLoaded: true })
            {
                _angle.Value = (decimal)Math.Clamp(item.Angle, -45, 45);
                _cropCorners.Checked = item.AngleCropsCorners;
                _brightness.Value = BrightnessToSlider(item.Brightness);
                _colour.Value = ColourToSlider(item.Colour);
                _bw.Checked = item.BlackAndWhite;
                _sharpen.Value = Math.Clamp(item.Sharpen, 0, 100);
                _resizeW.Value = Math.Clamp(item.Size.Width, 1, MaxPixels);
                _resizeH.Value = Math.Clamp(item.Size.Height, 1, MaxPixels);
            }
            UpdateAdjustLabels();
        }
        finally { _updatingUi = false; }

        UpdateInfo();
        UpdateUiState();
    }

    private void UpdateAdjustLabels()
    {
        _brightnessValue.Text = $"{_brightness.Value}%";
        _colourValue.Text = _bw.Checked ? "(Black & White)" : $"{_colour.Value}%";
    }

    // Sliders show 0-100 % with 50 % = unchanged; pictures store brightness -100..100 and colour 0..200 %.
    private static int BrightnessToSlider(int brightness) => Math.Clamp((brightness + 100) / 2, 0, 100);
    private static int SliderToBrightness(int slider) => slider * 2 - 100;
    private static int ColourToSlider(int colour) => Math.Clamp(colour / 2, 0, 100);
    private static int SliderToColour(int slider) => slider * 2;

    private void UpdateInfo()
    {
        var item = Current;
        if (item == null)
        {
            _infoName.Text = "No picture selected";
            _infoDetails.Text = "";
            _infoStatus.Text = "";
            Text = AppName;
            return;
        }

        _infoName.Text = item.DisplayName;
        long bytes = 0;
        try { bytes = new FileInfo(item.FilePath).Length; } catch { }
        var size = item.Size;
        var onDisk = item.IsNew ? "not saved yet" : $"{bytes / 1024.0 / 1024.0:0.0} MB on disk";
        _infoDetails.Text = $"{size.Width} × {size.Height} px  ·  {(item.IsPng ? "PNG" : "JPG")}  ·  {onDisk}\n{item.Folder}";
        _tip.SetToolTip(_infoDetails, item.FilePath);

        var notes = new List<string>();
        if (item.IsNew) notes.Add($"New picture: it is saved as \"{item.DisplayName}\" in this folder when you save it.");
        else if (item.PendingName != null) notes.Add($"Will be renamed from \"{item.FileName}\" when saved.");
        if (item.PixelsChanged && !item.IsNew) notes.Add("Unsaved changes.");
        _infoStatus.Text = string.Join("\n", notes);
        _infoStatus.Visible = notes.Count > 0;

        Text = $"{(item.IsDirty ? "● " : "")}{item.DisplayName}  ({_current + 1} of {_items.Count}) - {AppName}";
    }

    private void UpdateUiState()
    {
        var item = Current;
        bool anyLoaded = _items.Any(i => i.IsLoaded);
        bool crop = _viewer.CropMode, overlay = _viewer.OverlayMode, placing = crop || overlay;
        bool ready = !_busy && item is { IsLoaded: true };
        bool edit = ready && !placing;

        _addFilesBtn.Enabled = _addFolderBtn.Enabled = !_busy;
        _removeBtn.Enabled = !_busy && item != null;
        _clearBtn.Enabled = !_busy && _items.Count > 0;
        _saveCurrentItem.Enabled = edit && item!.IsDirty;
        _saveAllItem.Enabled = !_busy && !placing && _items.Any(i => i.IsLoaded && i.IsDirty);
        _saveMenu.Enabled = !_busy && !placing && anyLoaded;
        _undoBtn.Enabled = edit && item!.CanUndo;
        _revertBtn.Enabled = edit && item!.IsDirty && !item.IsNew; // a new picture has no file to go back to
        _panoramaBtn.Enabled = !_busy && !placing;
        _prevBtn.Enabled = !_busy && _current > 0;
        _nextBtn.Enabled = !_busy && _current < _items.Count - 1;
        _zoomInBtn.Enabled = _zoomOutBtn.Enabled = _fitBtn.Enabled = _actualBtn.Enabled = _viewer.Image != null;

        foreach (var c in _editControls) c.Enabled = edit;
        _colour.Enabled = edit && !_bw.Checked;
        _autoCorrect.Text = item?.Levels != null ? "Remove auto correct" : "Auto correct";
        _angleReset.Enabled = edit && _angle.Value != 0;
        _cropStart.Visible = !crop;
        _cropOptions.Visible = crop;
        _cropApply.Enabled = _cropCancel.Enabled = _cropAspect.Enabled = crop && !_busy;
        _overlayStart.Enabled = edit;
        bool text = overlay && _placingText != null;
        _overlayStart.Checked = overlay && !text;
        _textStart.Enabled = edit;
        _textStart.Checked = text;
        if (text && Controls.GetChildIndex(_textBar) > Controls.GetChildIndex(_tools))
            Controls.SetChildIndex(_textBar, Controls.GetChildIndex(_tools)); // keep it below the toolbar
        _textBar.Visible = text;
        foreach (var c in new ToolStripItem[] { _textInput, _textFont, _textSize, _textBold, _textItalic, _textUnderline, _alignLeft, _alignCentre, _alignRight, _textColour, _textOutline, _textApply, _textCancel })
            c.Enabled = text && !_busy;
        if (overlay && Controls.GetChildIndex(_overlayBar) > Controls.GetChildIndex(_tools))
            Controls.SetChildIndex(_overlayBar, Controls.GetChildIndex(_tools)); // keep it below the toolbar
        _overlayBar.Visible = overlay && !text;
        _overlaySize.Enabled = overlay && !_busy;
        foreach (var c in new ToolStripItem[] { _overlayCentre, _overlayActual, _overlayApply, _overlayCancel })
            c.Enabled = overlay && !_busy;

        bool batch = !_busy && !placing && anyLoaded;
        _allLandscape.Enabled = _allPortrait.Enabled = batch;

        // Only offer the shapes that are in the carousel (a square picture counts as landscape).
        bool anyLandscape = _items.Any(i => i.Size.Width >= i.Size.Height);
        bool anyPortrait = _items.Any(i => i.Size.Width < i.Size.Height);
        _landscapeRow.Visible = anyLandscape;
        _portraitRow.Visible = anyPortrait;
        _allNote.Text = anyLandscape && anyPortrait ? "All pictures (leave a box empty to skip that shape):" : "All pictures:";
        string landText = anyLandscape ? _allLandscape.Text.Trim() : "", portText = anyPortrait ? _allPortrait.Text.Trim() : "";
        bool land = ParsePixels(landText, out _), port = ParsePixels(portText, out _);
        SetError(_allLandscape, landText.Length > 0 && !land);
        SetError(_allPortrait, portText.Length > 0 && !port);
        _resizeAll.Enabled = batch && (land || port) &&
            (landText.Length == 0 || land) && (portText.Length == 0 || port);

        _renameAll.Enabled = batch;
        _carousel.Enabled = !_busy;
    }

    private static void SetError(TextBox box, bool error) =>
        box.BackColor = error && box.Enabled ? Color.MistyRose : SystemColors.Window;

    private static bool ParsePixels(string text, out int value) =>
        int.TryParse(text.Trim(), out value) && value is > 0 and <= MaxPixels;

    private static bool IsValidBaseName(string name) => NameDialog.IsValidBaseName(name);

    /// <summary>Call after changing the selected picture's pixels or settings.</summary>
    private void AfterEdit(ImageItem item, string? status = null)
    {
        if (item == Current) ShowCurrent(resetView: false);
        _thumbsToRefresh.Add(item);
        _thumbTimer.Stop();
        _thumbTimer.Start();
        _carousel.Invalidate();
        if (status != null) SetStatus(status);
    }

    private void RefreshPendingThumbnails()
    {
        _thumbTimer.Stop();
        foreach (var item in _thumbsToRefresh)
        {
            if (!item.IsLoaded || item.IsRemoved) continue;
            try { item.SetThumbnail(ImageOps.CreateThumbnail(item.Image!, _carousel.ThumbPixels, item.Adjustment)); }
            catch { /* keep the old thumbnail */ }
        }
        _thumbsToRefresh.Clear();
        _carousel.Invalidate();
    }

    // =====================================================================
    // Loading, adding and removing pictures
    // =====================================================================

    private void AddFilesDialog()
    {
        using var dlg = new OpenFileDialog { Title = "Add pictures", Filter = ImageIO.OpenFilter, Multiselect = true };
        if (_lastFolder != null) dlg.InitialDirectory = _lastFolder;
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.FileNames.Length == 0) return;
        _lastFolder = Path.GetDirectoryName(dlg.FileNames[0]);
        AddPaths(dlg.FileNames);
    }

    private void AddFolderDialog()
    {
        using var dlg = new FolderBrowserDialog { Description = "Add all JPG and PNG pictures in a folder", UseDescriptionForTitle = true };
        if (_lastFolder != null) dlg.InitialDirectory = _lastFolder;
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _lastFolder = dlg.SelectedPath;
        var paths = Directory.EnumerateFiles(dlg.SelectedPath).Where(ImageIO.IsSupported).ToList();
        if (paths.Count == 0)
        {
            MessageBox.Show(this, "No .jpg, .jpeg or .png files were found in that folder.", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        AddPaths(paths);
    }

    private void AddPaths(IEnumerable<string> paths)
    {
        if (_busy) return;
        var existing = _items.Select(i => i.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = paths.Where(ImageIO.IsSupported)
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (candidates.Count == 0)
        {
            MessageBox.Show(this, "No JPG or PNG pictures were selected.", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        int already = candidates.RemoveAll(existing.Contains);
        if (candidates.Count == 0)
        {
            MessageBox.Show(this, "Those pictures are already in the carousel.", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var newItems = new List<ImageItem>();
        var failed = new List<string>();
        Cursor = Cursors.WaitCursor;
        try
        {
            foreach (var p in candidates)
            {
                try { newItems.Add(new ImageItem(p, ImageIO.ReadSize(p))); }
                catch { failed.Add(Path.GetFileName(p)); }
            }
        }
        finally { Cursor = Cursors.Default; }

        if (failed.Count > 0)
            ShowList("These files could not be read and were skipped:", failed, MessageBoxIcon.Warning);
        if (newItems.Count == 0) return;

        var toLoad = CheckMemory(newItems);
        if (toLoad == null) return;

        bool wasEmpty = _items.Count == 0;
        _items.AddRange(toLoad);
        _carousel.SetItems(_items);
        StartLoading(toLoad);
        if (wasEmpty) Navigate(0, force: true);
        else UpdateUiState();

        var msg = $"Added {toLoad.Count} picture(s).";
        if (already > 0) msg += $" {already} already in the carousel were skipped.";
        SetStatus(msg);
    }

    /// <summary>
    /// Every picture is held in memory fully decoded. Warns when the selection would need more memory
    /// than is free, suggesting a manageable number. Returns the items to load, or null to cancel.
    /// </summary>
    private List<ImageItem>? CheckMemory(List<ImageItem> newItems)
    {
        long stillLoading = _items.Where(i => !i.IsLoaded).Sum(i => i.EstimatedBytes);
        long free = SystemMemory.AvailableBytes;
        // Windows makes room by moving idle programs out of RAM, so more than the "free" figure can be
        // used comfortably: allow up to a share of all RAM for ImageEdit's pictures. Never go past what
        // Windows can actually hand out (RAM + page file), as loading would then fail.
        long loaded = _items.Where(i => i.IsLoaded).Sum(i => i.EstimatedBytes);
        long comfortable = Math.Max((long)(free * UsableShareOfFree),
                                    (long)(SystemMemory.TotalBytes * ShareOfRamForPictures) - loaded);
        long hardLimit = SystemMemory.CommitAvailableBytes - CommitReserve;
        long budget = Math.Min(comfortable, hardLimit) - WorkingReserve - stillLoading;
        long need = newItems.Sum(i => i.EstimatedBytes);
        if (need <= budget) return newItems;

        // Suggest a number that leaves 20% to spare below the most the computer could take.
        int fits = 0;
        long acc = 0, suggestedBudget = (long)(budget * SuggestedShareOfMaximum);
        foreach (var item in newItems)
        {
            if (acc + item.EstimatedBytes > suggestedBudget) break;
            acc += item.EstimatedBytes;
            fits++;
        }

        int already = _items.Count;
        string inCarousel = already > 0 ? $" on top of the {already} already in the carousel" : "";
        var loadSome = new TaskDialogCommandLinkButton($"Load the first {fits}",
            "Recommended. Once you've finished with them, save and remove them from the carousel, then add the rest.");
        var loadAll = new TaskDialogCommandLinkButton($"Load all {newItems.Count} anyway",
            "Your computer may become very slow, and some pictures may fail to load.");
        var page = new TaskDialogPage
        {
            Caption = AppName,
            Heading = $"{newItems.Count} pictures is too many to load at once",
            Text = "Pictures take up a lot of memory while they are open for editing.\n\n" +
                   (fits > 0
                       ? $"This computer can comfortably take about {fits} of these pictures{inCarousel}."
                       : "There isn't enough memory for any more pictures right now. Remove some pictures from the carousel or close other programs first."),
            Icon = TaskDialogIcon.Warning,
            Buttons = { TaskDialogButton.Cancel },
            DefaultButton = TaskDialogButton.Cancel,
        };
        if (fits > 0)
        {
            page.Buttons.Insert(0, loadSome);
            page.DefaultButton = loadSome;
        }
        page.Buttons.Insert(fits > 0 ? 1 : 0, loadAll);

        var result = TaskDialog.ShowDialog(this, page);
        if (result == loadSome) return newItems.Take(fits).ToList();
        if (result == loadAll) return newItems;
        return null;
    }

    private void StartLoading(List<ImageItem> items)
    {
        _loadPending += items.Count;
        _loadTotal += items.Count;
        UpdateLoadProgress();

        var token = _loadCts.Token;
        int thumbPx = _carousel.ThumbPixels;
        Task.Run(() =>
        {
            try
            {
                Parallel.ForEach(items,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4), CancellationToken = token },
                    item =>
                    {
                        Bitmap? bmp = null, thumb = null;
                        System.Drawing.Imaging.PropertyItem[] props = [];
                        string? error = null;
                        if (!item.IsRemoved)
                        {
                            try
                            {
                                (bmp, props) = ImageIO.Load(item.FilePath);
                                thumb = ImageOps.CreateThumbnail(bmp, thumbPx, null);
                            }
                            catch (Exception ex)
                            {
                                bmp?.Dispose();
                                thumb?.Dispose();
                                bmp = thumb = null;
                                error = ex is OutOfMemoryException ? "not enough memory, or the file is damaged" : ex.Message;
                            }
                        }
                        try { BeginInvoke(() => OnItemLoaded(item, bmp, props, thumb, error)); }
                        catch { bmp?.Dispose(); thumb?.Dispose(); } // window closed
                    });
            }
            catch (OperationCanceledException) { }
        });
    }

    private void OnItemLoaded(ImageItem item, Bitmap? bmp, System.Drawing.Imaging.PropertyItem[] props, Bitmap? thumb, string? error)
    {
        _loadPending--;
        if (item.IsRemoved)
        {
            bmp?.Dispose();
            thumb?.Dispose();
        }
        else if (bmp == null)
        {
            _loadFailures.Add($"{item.FileName}: {error}");
            RemoveItems([item]);
        }
        else
        {
            item.SetLoaded(bmp, props, thumb);
            if (item == Current) ShowCurrent(resetView: true);
            _carousel.Invalidate();
        }

        UpdateLoadProgress();
        if (_loadPending == 0)
        {
            _loadTotal = 0;
            UpdateUiState();
            UpdateMemoryText();
            if (_loadFailures.Count > 0)
            {
                var failures = _loadFailures.ToList();
                _loadFailures.Clear();
                ShowList("These pictures could not be loaded and were removed from the carousel:", failures, MessageBoxIcon.Warning);
            }
        }
    }

    private void UpdateLoadProgress()
    {
        if (_busy) return;
        if (_loadPending > 0)
        {
            _statusProgress.Visible = true;
            _statusProgress.Maximum = Math.Max(1, _loadTotal);
            _statusProgress.Value = Math.Clamp(_loadTotal - _loadPending, 0, _statusProgress.Maximum);
            SetStatus($"Loading pictures... {_loadTotal - _loadPending} of {_loadTotal}");
        }
        else
        {
            _statusProgress.Visible = false;
            if (_statusText.Text?.StartsWith("Loading pictures") == true) SetStatus($"{_items.Count} picture(s) loaded.");
        }
    }

    private void RemoveCurrent()
    {
        var item = Current;
        if (item == null || _busy) return;
        if (item.IsDirty && MessageBox.Show(this,
                item.IsNew
                    ? $"\"{item.DisplayName}\" is a new picture that hasn't been saved.\n\nRemove it from the carousel? It will be lost."
                    : $"\"{item.DisplayName}\" has unsaved changes.\n\nRemove it from the carousel and discard the changes? (The file itself is not deleted.)",
                AppName, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK)
            return;
        RemoveItems([item]);
        SetStatus($"Removed \"{item.DisplayName}\" from the carousel.");
    }

    private void RemoveAll()
    {
        if (_items.Count == 0 || _busy) return;
        int dirty = _items.Count(i => i.IsDirty);
        var text = dirty > 0
            ? $"{dirty} picture(s) have unsaved changes.\n\nRemove all {_items.Count} pictures from the carousel and discard the changes? (Files are not deleted.)"
            : $"Remove all {_items.Count} pictures from the carousel? (Files are not deleted.)";
        if (MessageBox.Show(this, text, AppName, MessageBoxButtons.OKCancel,
                dirty > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK)
            return;
        RemoveItems(_items.ToList());
        SetStatus("All pictures removed from the carousel.");
    }

    private void RemoveItems(IReadOnlyCollection<ImageItem> remove)
    {
        var cur = Current;
        int oldIndex = _current;
        if (cur != null && remove.Contains(cur)) { _viewer.CropMode = false; EndOverlayPlacement(); }
        _straightenTimer.Stop();
        if (cur == null || remove.Contains(cur)) _viewer.SetImage(null, resetView: true);

        foreach (var item in remove)
        {
            _items.Remove(item);
            _thumbsToRefresh.Remove(item);
            item.Dispose();
        }
        _carousel.SetItems(_items);

        if (cur == null || remove.Contains(cur))
        {
            _current = -1;
            if (_items.Count > 0) Navigate(Math.Clamp(oldIndex, 0, _items.Count - 1), force: true);
            else ShowCurrent(resetView: true);
        }
        else
        {
            _current = _items.IndexOf(cur);
            _carousel.SelectedIndex = _current;
            UpdateInfo();
            UpdateUiState();
        }
        GC.Collect();
        UpdateMemoryText();
    }

    private void Navigate(int index, bool force = false)
    {
        if (_busy || index < 0 || index >= _items.Count || (index == _current && !force)) return;
        FlushStraighten();
        CancelModes();
        var previous = Current;
        if (previous != null && previous != _items[index])
            previous.Leave(); // bake in straightening and free undo memory
        _current = index;
        ShowCurrent(resetView: true);
    }

    // =====================================================================
    // Editing
    // =====================================================================

    /// <summary>Applies a pixel operation to the selected picture.</summary>
    private void Geometry(string status, Func<Bitmap, Bitmap> operation)
    {
        var item = Current;
        if (_busy || item is not { IsLoaded: true }) return;
        FlushStraighten();
        Cursor = Cursors.WaitCursor;
        try { item.ApplyGeometry(operation); }
        catch (Exception ex)
        {
            ShowError("That change could not be made", ex);
            return;
        }
        finally { Cursor = Cursors.Default; }
        AfterEdit(item, status);
    }

    private void FlushStraighten()
    {
        if (!_straightenTimer.Enabled) return;
        _straightenTimer.Stop();
        ApplyStraighten();
    }

    private void ApplyStraighten()
    {
        var item = Current;
        if (item is not { IsLoaded: true } || _busy) return;
        double angle = (double)_angle.Value;
        bool crop = _cropCorners.Checked;
        if (Math.Abs(angle - item.Angle) < 0.001 && (crop == item.AngleCropsCorners || angle == 0)) return;

        Cursor = Cursors.WaitCursor;
        try { item.SetStraighten(angle, crop); }
        catch (Exception ex)
        {
            ShowError("The picture could not be rotated", ex);
            return;
        }
        finally { Cursor = Cursors.Default; }
        AfterEdit(item, angle == 0 ? "Straightening removed." : $"Rotated {Math.Abs(angle):0.0}° {(angle > 0 ? "clockwise" : "anticlockwise")}.");
    }

    private void AutoLevel()
    {
        var item = Current;
        if (item is not { IsLoaded: true } || _busy) return;
        _straightenTimer.Stop();

        double? angle;
        Cursor = Cursors.WaitCursor;
        try
        {
            // Analyse the picture as it is without the current straighten angle.
            lock (item.Committed!) angle = HorizonDetector.Detect(item.Committed!);
        }
        finally { Cursor = Cursors.Default; }

        if (angle == null)
        {
            MessageBox.Show(this,
                "No clear horizon or straight lines were found in this picture.\n\nUse the angle buttons to straighten it by hand.",
                AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (Math.Abs(angle.Value) < 0.05)
        {
            _angle.Value = 0;
            FlushStraighten();
            SetStatus("Auto level: the picture already looks level.");
            return;
        }

        _angle.Value = (decimal)Math.Clamp(angle.Value, -45, 45);
        FlushStraighten();
        SetStatus($"Auto level: rotated {Math.Abs(angle.Value):0.0}° {(angle > 0 ? "clockwise" : "anticlockwise")}. Fine-tune with the ½° buttons if needed.");
    }

    // ---------- Crop ----------

    private float SelectedAspect()
    {
        var size = Current?.Size ?? new Size(1, 1);
        bool portrait = size.Height > size.Width;
        float ratio = _cropAspect.SelectedIndex switch
        {
            1 => (float)size.Width / size.Height,
            2 => 1f,
            3 => 4f / 3,
            4 => 3f / 2,
            5 => 16f / 9,
            6 => 5f / 4,
            _ => 0f,
        };
        if (_cropAspect.SelectedIndex >= 3 && portrait) ratio = 1 / ratio;
        return ratio;
    }

    private void StartCrop()
    {
        if (Current is not { IsLoaded: true } || _busy) return;
        FlushStraighten();
        _viewer.CropAspect = SelectedAspect();
        _viewer.CropMode = true;
        _viewer.Focus();
        UpdateUiState();
        SetStatus("Crop: drag the box or its handles, then press Enter or \"Apply crop\". Esc cancels.");
    }

    private void ApplyCrop()
    {
        if (!_viewer.CropMode) return;
        var area = _viewer.CropPixels;
        _viewer.CropMode = false;
        UpdateUiState();
        var item = Current;
        if (item?.Image == null || area.Width < 1 || area.Height < 1) return;
        if (area == new Rectangle(Point.Empty, item.Image.Size)) { SetStatus("Crop covers the whole picture - nothing to do."); return; }
        Geometry($"Cropped to {area.Width} × {area.Height}.", b => ImageOps.Crop(b, area));
    }

    private void CancelCrop()
    {
        if (!_viewer.CropMode) return;
        _viewer.CropMode = false;
        UpdateUiState();
        SetStatus("Crop cancelled.");
    }

    private void CancelModes()
    {
        if (_viewer.CropMode) CancelCrop();
        if (_viewer.OverlayMode) CancelOverlay();
    }

    // ---------- Overlay ----------

    /// <summary>
    /// Asks which transparent picture to place over the current one (a file, or one already loaded),
    /// then lets the user move and resize it in the viewer.
    /// </summary>
    private void StartOverlay()
    {
        var item = Current;
        if (item is not { IsLoaded: true } || _busy) return;
        CancelModes();
        FlushStraighten();

        // Transparent pictures already loaded: those in the carousel (except this one) and any imported before.
        var carouselItems = _items.Where(i => i != item && i.IsLoaded && i.Image is { } img && ImageOps.HasAlpha(img)).ToList();
        var choices = carouselItems.Select(i => new OverlayChoice(i.DisplayName, true, i.Image!, i.Adjustment))
            .Concat(_importedOverlays.Select(o => new OverlayChoice(Path.GetFileName(o.Path), false, o.Bitmap, null)))
            .ToList();

        (Bitmap Bitmap, string Name)? picked = null;
        try
        {
            if (choices.Count == 0) picked = ImportOverlayFile();
            else
            {
                var useLoaded = new TaskDialogCommandLinkButton("Use a picture that is already loaded",
                    $"{choices.Count} transparent picture(s): those in the carousel and any you imported from a file before.");
                var fromFile = new TaskDialogCommandLinkButton("Choose a file...",
                    "Pick a PNG picture with a transparent background from your computer.");
                var page = new TaskDialogPage
                {
                    Caption = AppName,
                    Heading = "Add an overlay",
                    Text = $"Which transparent picture do you want to place over \"{item.DisplayName}\"?",
                    Icon = TaskDialogIcon.Information,
                    Buttons = { useLoaded, fromFile, TaskDialogButton.Cancel },
                    DefaultButton = useLoaded,
                };
                var answer = TaskDialog.ShowDialog(this, page);
                if (answer == fromFile) picked = ImportOverlayFile();
                else if (answer == useLoaded)
                {
                    using var picker = new OverlayPicker(choices);
                    if (picker.ShowDialog(this) != DialogResult.OK || picker.SelectedIndex < 0) return;
                    int index = picker.SelectedIndex;
                    if (index < carouselItems.Count)
                    {
                        // Take a copy as the picture looks now (its own colour adjustments included).
                        var src = carouselItems[index];
                        if (src.IsRemoved || src.Image is not { } img) return;
                        Bitmap copy;
                        lock (img) copy = ImageOps.Render(img, src.Adjustment, png: true);
                        picked = (copy, src.DisplayName);
                    }
                    else
                    {
                        var imported = _importedOverlays[index - carouselItems.Count];
                        Bitmap copy;
                        lock (imported.Bitmap) copy = ImageOps.Render(imported.Bitmap, null, png: true);
                        picked = (copy, Path.GetFileName(imported.Path));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            ShowError("The overlay could not be prepared", ex);
            return;
        }
        if (picked is not { } p) return;

        // The picture may have changed while a dialog was open.
        if (Current != item || item.Image == null || _busy) { p.Bitmap.Dispose(); return; }
        _placingOverlay = p.Bitmap;
        _placingName = p.Name;
        _overlayTitle.Text = $"Overlay: {p.Name}";
        _viewer.BeginOverlay(p.Bitmap);
        _viewer.Focus();
        UpdateUiState();
        SetStatus($"Overlay \"{p.Name}\": drag to move, drag a corner to resize. Enter or \"Apply overlay\" places it; Esc cancels.");
    }

    /// <summary>
    /// Opens a picture to use as an overlay and remembers it for next time.
    /// Returns a copy for placing (owned by the caller), or null if cancelled.
    /// </summary>
    private (Bitmap Bitmap, string Name)? ImportOverlayFile()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Choose a picture with a transparent background",
            Filter = "Pictures with transparency (*.png)|*.png|All pictures (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg",
        };
        if (_lastFolder != null) dlg.InitialDirectory = _lastFolder;
        if (dlg.ShowDialog(this) != DialogResult.OK) return null;
        var path = Path.GetFullPath(dlg.FileName);
        var name = Path.GetFileName(path);

        Bitmap bmp;
        Cursor = Cursors.WaitCursor;
        try { bmp = ImageIO.Load(path).Bitmap; }
        catch (Exception ex)
        {
            ShowError($"\"{name}\" could not be opened", ex);
            return null;
        }
        finally { Cursor = Cursors.Default; }

        if (!ImageOps.HasAlpha(bmp) && MessageBox.Show(this,
                $"\"{name}\" has no transparent areas, so it will cover a solid rectangle of the picture.\n\nUse it anyway?",
                AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            bmp.Dispose();
            return null;
        }

        // Remember it (replacing an earlier import of the same file) so it can be picked again later.
        int existing = _importedOverlays.FindIndex(o => string.Equals(o.Path, path, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
        {
            _importedOverlays[existing].Bitmap.Dispose();
            _importedOverlays.RemoveAt(existing);
        }
        _importedOverlays.Add(new ImportedOverlay(path, bmp));
        return (ImageOps.Render(bmp, null, png: true), name);
    }

    private void UpdateOverlaySizeUi()
    {
        if (_placingOverlay == null) { _overlayPixels.Text = ""; return; }
        if (_placingText != null)
        {
            // Text: dragging a corner changes the font size, so keep the size box in step.
            float size = _textBaseSize * _viewer.OverlayRect.Height / Math.Max(1, _textBaseHeight);
            _placingText = _placingText with { Size = size };
            _updatingUi = true;
            try { _textSize.Text = size.ToString("0"); }
            finally { _updatingUi = false; }
            return;
        }
        var r = _viewer.OverlayRect;
        _updatingUi = true;
        try
        {
            var percent = (decimal)Math.Round(r.Width * 100 / _placingOverlay.Width);
            _overlaySize.Value = Math.Clamp(percent, _overlaySize.Minimum, _overlaySize.Maximum);
        }
        finally { _updatingUi = false; }
        _overlayPixels.Text = $"{(int)Math.Round(r.Width)} × {(int)Math.Round(r.Height)} px";
    }

    /// <summary>
    /// Places the overlay into the picture (undoable). The picture's brightness/colour settings are baked in
    /// first, so the overlay keeps its own colours.
    /// </summary>
    private void ApplyOverlay()
    {
        var item = Current;
        var overlay = _placingOverlay;
        if (!_viewer.OverlayMode || overlay == null || item is not { IsLoaded: true } || _busy) return;
        var area = _viewer.OverlayRect;
        var name = _placingName;
        _placingOverlay = null;
        var text = _placingText;
        _placingText = null;
        if (text != null && string.IsNullOrWhiteSpace(text.Text))
        {
            _viewer.EndOverlay();
            overlay.Dispose();
            UpdateUiState();
            SetStatus("No text was typed, so nothing was added.");
            return;
        }
        if (text != null && item.Image is { } pic)
        {
            _lastText = text;
            _lastTextFraction = Math.Clamp(text.Size / pic.Height, 0.005f, 0.5f); // same size, relative to the picture, next time
        }
        _viewer.EndOverlay();
        UpdateUiState();

        var matrix = item.Adjustment;
        bool png = item.IsPng;
        int sharpen = item.Sharpen;
        Cursor = Cursors.WaitCursor;
        try
        {
            item.ApplyWithAdjustmentsBaked(b =>
            {
                Bitmap result;
                result = RenderForSave(b, matrix, sharpen, png);
                try
                {
                    if (text != null) TextOverlay.Draw(result, text, area); // drawn from outlines: crisp at any size
                    else ImageOps.DrawOverlay(result, overlay, area);
                }
                catch { result.Dispose(); throw; }
                return result;
            });
        }
        catch (Exception ex)
        {
            ShowError("The overlay could not be placed", ex);
            return;
        }
        finally
        {
            overlay.Dispose();
            Cursor = Cursors.Default;
        }
        if (text != null) AfterEdit(item, $"Added the text \"{text.Text}\". Undo (Ctrl+Z) removes it.");
        else AfterEdit(item, $"Placed \"{name}\" ({(int)Math.Round(area.Width)} × {(int)Math.Round(area.Height)} px). Undo (Ctrl+Z) removes it.");
    }

    // ---------- Text ----------

    /// <summary>Starts placing text on the current picture, using the font, colour and style used last time.</summary>
    private void StartText()
    {
        var item = Current;
        if (item is not { IsLoaded: true } || item.Image is not { } img || _busy) return;
        CancelModes();
        FlushStraighten();

        float size = MathF.Round(Math.Max(8, img.Height * _lastTextFraction));
        var style = (_lastText ?? new TextStyle("", "Segoe UI", size, Color.White, true, false)) with { Text = "Your text", Size = size };

        _updatingUi = true;
        try
        {
            _textInput.Text = style.Text;
            FitTextInputHeight();
            int fontIndex = _textFont.Items.IndexOf(style.FontName);
            if (fontIndex < 0) fontIndex = _textFont.Items.IndexOf("Arial");
            _textFont.SelectedIndex = Math.Max(0, fontIndex);
            style = style with { FontName = _textFont.SelectedItem as string ?? style.FontName };

            // Sizes to choose from, in proportion to this picture (1 % to 30 % of its height).
            _textSize.Items.Clear();
            foreach (var pct in new[] { 1, 1.5, 2, 3, 4, 5, 6, 8, 10, 12, 15, 20, 25, 30 })
                _textSize.Items.Add(NiceNumber(img.Height * pct / 100).ToString());
            _textSize.Text = size.ToString("0");
            _textBold.Checked = style.Bold;
            _textItalic.Checked = style.Italic;
            _textUnderline.Checked = style.Underline;
            ShowAlign(style.Align);
            ShowOutline(style.OutlineWidth, style.OutlineColour.A > 0 ? style.OutlineColour : Color.Black);
            _palette.Selected = style.Colour;
            SetColourSwatch(style.Colour);
        }
        finally { _updatingUi = false; }

        Bitmap bmp;
        try { bmp = TextOverlay.Render(style); }
        catch (Exception ex)
        {
            ShowError("The text could not be drawn", ex);
            return;
        }
        _placingText = style;
        _textBaseSize = style.Size;
        _textBaseHeight = TextOverlay.NaturalBox(style).Height;
        _placingOverlay = bmp;
        _placingName = "text";
        _viewer.BeginOverlay(bmp);
        UpdateUiState();
        _textInput.Focus();
        _textInput.SelectAll(); // so typing replaces "Your text"
        SetStatus("Text: type your text (Shift+Enter for a new line), pick a font, size and colour, then drag it into place. Enter or \"Apply text\" adds it; Esc cancels.");
    }

    /// <summary>Changes the text being placed and redraws its preview, keeping it centred where it is.</summary>
    private void UpdateText(Func<TextStyle, TextStyle> change)
    {
        if (_updatingUi || _placingText == null || !_viewer.OverlayMode) return;
        var style = change(_placingText);
        if (style == _placingText) return;
        Bitmap bmp;
        RectangleF box;
        try
        {
            bmp = TextOverlay.Render(style);
            box = TextOverlay.NaturalBox(style);
        }
        catch { return; } // e.g. a font that can't draw this text: keep the previous preview
        var old = _placingOverlay;
        var r = _viewer.OverlayRect;
        var centre = new PointF(r.X + r.Width / 2, r.Y + r.Height / 2);
        _placingText = style;
        _textBaseSize = style.Size;
        _textBaseHeight = box.Height;
        _placingOverlay = bmp;
        _viewer.ReplaceOverlay(bmp, new RectangleF(centre.X - box.Width / 2, centre.Y - box.Height / 2, box.Width, box.Height));
        old?.Dispose();
    }

    private void SetAlign(StringAlignment align)
    {
        ShowAlign(align);
        UpdateText(s => s with { Align = align });
    }

    private void ShowAlign(StringAlignment align)
    {
        _alignLeft.Checked = align == StringAlignment.Near;
        _alignCentre.Checked = align == StringAlignment.Center;
        _alignRight.Checked = align == StringAlignment.Far;
    }

    /// <summary>
    /// Changes the outline thickness and/or colour. Picking a colour while there is no outline turns on a medium one.
    /// </summary>
    private void SetOutline(float? width, Color? colour)
    {
        if (_placingText == null) return;
        float w = width ?? (_placingText.OutlineWidth > 0 ? _placingText.OutlineWidth : OutlineWidths[2].Width);
        var c = colour ?? (_placingText.OutlineColour.A > 0 ? _placingText.OutlineColour : Color.Black);
        ShowOutline(w, c);
        UpdateText(s => s with { OutlineWidth = w, OutlineColour = c });
    }

    private void ShowOutline(float width, Color colour)
    {
        foreach (var item in _textOutline.DropDownItems.OfType<ToolStripMenuItem>())
            item.Checked = item.Tag is float f && Math.Abs(f - width) < 0.001f;
        _outlinePalette.Selected = colour;
        _outlinePalette.Invalidate();
        var old = _textOutline.Image;
        _textOutline.Image = width > 0 ? OutlineIcon(colour) : null;
        old?.Dispose();
    }

    /// <summary>Makes the text box tall enough for its lines (1 to 4).</summary>
    private void FitTextInputHeight()
    {
        var box = _textInput.TextBox;
        int lines = Math.Clamp(box.Lines.Length, 1, 4);
        int h = box.PreferredHeight + (lines - 1) * box.Font.Height;
        if (_textInput.Height != h)
        {
            _textInput.Height = h;
            box.ScrollBars = box.Lines.Length > 4 ? ScrollBars.Vertical : ScrollBars.None;
        }
    }

    private static Bitmap AlignIcon(StringAlignment align)
    {
        var bmp = new Bitmap(16, 16);
        using var g = Graphics.FromImage(bmp);
        int[] widths = [12, 8, 12, 6];
        for (int i = 0; i < widths.Length; i++)
        {
            int w = widths[i];
            int x = align switch { StringAlignment.Near => 2, StringAlignment.Center => 2 + (12 - w) / 2, _ => 14 - w };
            g.FillRectangle(Brushes.DimGray, x, 3 + i * 3, w, 2);
        }
        return bmp;
    }

    /// <summary>An outlined "A" in the outline colour, shown on the Outline button.</summary>
    private static Bitmap OutlineIcon(Color colour)
    {
        var bmp = new Bitmap(16, 16);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var path = new System.Drawing.Drawing2D.GraphicsPath();
        using (var family = new FontFamily("Segoe UI"))
            path.AddString("A", family, (int)FontStyle.Bold, 15, new PointF(0, -2), StringFormat.GenericTypographic);
        using var pen = new Pen(colour, 3) { LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
        g.DrawPath(pen, path);
        g.FillPath(Brushes.White, path);
        return bmp;
    }

    /// <summary>Shows the chosen colour as a small swatch on the Colour button.</summary>
    private void SetColourSwatch(Color colour)
    {
        var swatch = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(swatch))
        {
            using var b = new SolidBrush(colour);
            g.FillRectangle(b, 0, 0, 16, 16);
            g.DrawRectangle(Pens.Gray, 0, 0, 15, 15);
        }
        var old = _textColour.Image;
        _textColour.Image = swatch;
        old?.Dispose();
    }

    /// <summary>Rounds to two significant figures (e.g. 218 -> 220), for tidy size choices.</summary>
    private static int NiceNumber(double v)
    {
        if (v < 10) return Math.Max(2, (int)Math.Round(v));
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(v)) - 1);
        return (int)(Math.Round(v / magnitude) * magnitude);
    }

    private void CancelOverlay()
    {
        if (!_viewer.OverlayMode) return;
        EndOverlayPlacement();
        UpdateUiState();
        SetStatus(_placingText != null ? "Text cancelled." : "Overlay cancelled.");
    }

    private void EndOverlayPlacement()
    {
        _viewer.EndOverlay();
        _placingOverlay?.Dispose();
        _placingOverlay = null;
        _placingText = null;
        _overlayPixels.Text = "";
    }

    // ---------- Brightness & colour ----------

    /// <summary>
    /// Analyses the picture and corrects exposure, contrast and washed-out colour; if a correction is
    /// already on, removes it (restoring the brightness/colour settings from before).
    /// </summary>
    private void ToggleAutoCorrect()
    {
        var item = Current;
        if (item is not { IsLoaded: true } || _busy) return;
        FlushStraighten();

        if (item.Levels is { } applied)
        {
            item.Levels = null;
            item.Brightness = applied.BrightnessBefore;
            item.Colour = applied.ColourBefore;
            AfterEdit(item, "Auto correct removed.");
            return;
        }

        AutoCorrectResult result;
        Cursor = Cursors.WaitCursor;
        try { result = AutoCorrect.Analyse(item.Image!, item.BlackAndWhite, item.Brightness, item.Colour); }
        catch (Exception ex)
        {
            ShowError("The picture could not be analysed", ex);
            return;
        }
        finally { Cursor = Cursors.Default; }

        if (!result.HasChanges)
        {
            SetStatus("Auto correct: this picture already looks well exposed, with good contrast and colour - nothing to change.");
            return;
        }

        item.Levels = result.Levels;
        item.Brightness = result.Brightness; // shown on the sliders, which can still be adjusted afterwards
        item.Colour = result.Colour;
        AfterEdit(item, "Auto correct applied. Click \"Remove auto correct\" to undo it.");
    }

    /// <summary>
    /// The final pixels: sharpened (if asked), then colour adjustments applied, in the file's pixel format.
    /// Same order as the viewer (it shows the sharpened copy with the adjustments drawn on top).
    /// </summary>
    internal static Bitmap RenderForSave(Bitmap img, Adjustment? adjustment, int sharpen, bool png)
    {
        if (sharpen <= 0)
        {
            lock (img) return ImageOps.Render(img, adjustment, png);
        }
        Bitmap sharp;
        lock (img) sharp = ImageOps.Copy(img);
        using (sharp)
        {
            ImageOps.SharpenInPlace(sharp, sharpen);
            return ImageOps.Render(sharp, adjustment, png);
        }
    }

    // ---------- Sharpen ----------
    // Sharpening changes pixels, so unlike brightness/colour it can't be applied while drawing. The viewer
    // shows a sharpened copy of the current picture, made in the background; saving applies the same.

    /// <summary>What the viewer should show: the sharpened preview if it is up to date, else the picture itself.</summary>
    private Bitmap? DisplayImage(ImageItem? item)
    {
        if (item?.Image is not { } img) return null;
        if (item.Sharpen > 0 && _sharpPreview != null && _sharpPreviewItem == item &&
            ReferenceEquals(_sharpPreviewSource, img) && _sharpPreviewAmount == item.Sharpen)
            return _sharpPreview;
        if (item.Sharpen > 0) { _sharpenTimer.Stop(); _sharpenTimer.Start(); } // (re)make it shortly
        return img;
    }

    private void DropSharpPreview()
    {
        _sharpenJob++; // forget any preview still being made
        var old = _sharpPreview;
        _sharpPreview = null;
        _sharpPreviewItem = null;
        _sharpPreviewSource = null;
        old?.Dispose();
    }

    private void OnSharpenChanged()
    {
        _sharpenValue.Text = _sharpen.Value.ToString();
        if (_updatingUi) return;
        var item = Current;
        if (item is not { IsLoaded: true }) return;
        item.Sharpen = _sharpen.Value;
        if (item.Sharpen == 0)
        {
            _sharpenTimer.Stop();
            _viewer.SetImage(item.Image, resetView: false);
            DropSharpPreview();
        }
        else { _sharpenTimer.Stop(); _sharpenTimer.Start(); }
        UpdateInfo();
        UpdateUiState();
        _carousel.Invalidate();
    }

    /// <summary>Makes the sharpened preview of the current picture in the background, then shows it.</summary>
    private void StartSharpenPreview()
    {
        var item = Current;
        if (item is not { IsLoaded: true } || item.Image is not { } img || item.Sharpen == 0) return;
        int amount = item.Sharpen, job = ++_sharpenJob;

        Bitmap work;
        try { lock (img) work = ImageOps.Copy(img); } // private copy, so the picture can change meanwhile
        catch { return; }
        Task.Run(() =>
        {
            try
            {
                ImageOps.SharpenInPlace(work, amount);
                BeginInvoke(() =>
                {
                    // Still wanted? (The slider, the picture or the selection may have changed.)
                    if (job != _sharpenJob || Current != item || !ReferenceEquals(item.Image, img) || item.Sharpen != amount)
                    {
                        work.Dispose();
                        return;
                    }
                    var old = _sharpPreview;
                    _sharpPreview = work;
                    _sharpPreviewItem = item;
                    _sharpPreviewSource = img;
                    _sharpPreviewAmount = amount;
                    _viewer.SetImage(work, resetView: false);
                    old?.Dispose();
                });
            }
            catch { work.Dispose(); } // e.g. the window closed
        });
    }

    private void OnAdjustChanged()
    {
        UpdateAdjustLabels();
        if (_updatingUi) return;
        var item = Current;
        if (item is not { IsLoaded: true }) return;
        item.Brightness = SliderToBrightness(_brightness.Value);
        item.Colour = SliderToColour(_colour.Value);
        item.BlackAndWhite = _bw.Checked;
        _viewer.SetAdjustment(item.Adjustment);
        _thumbsToRefresh.Add(item);
        _thumbTimer.Stop();
        _thumbTimer.Start();
        _carousel.Invalidate();
        UpdateInfo();
        UpdateUiState();
    }

    // ---------- Resize ----------

    private void LinkResize(bool widthChanged)
    {
        if (_updatingUi || !_keepRatio.Checked || Current?.Image is not { } img) return;
        _updatingUi = true;
        try
        {
            if (widthChanged)
                _resizeH.Value = Math.Clamp((decimal)Math.Round((double)_resizeW.Value * img.Height / img.Width), 1, MaxPixels);
            else
                _resizeW.Value = Math.Clamp((decimal)Math.Round((double)_resizeH.Value * img.Width / img.Height), 1, MaxPixels);
        }
        finally { _updatingUi = false; }
    }

    private void ResizeCurrent()
    {
        var item = Current;
        if (item?.Image is not { } img) return;
        int w = (int)_resizeW.Value, h = (int)_resizeH.Value;
        if (w == img.Width && h == img.Height) { SetStatus("The picture is already that size."); return; }
        Geometry($"Resized to {w} × {h}.", b => ImageOps.Resize(b, w, h));
    }

    private static Size TargetSize(Size s, int? landscapeWidth, int? portraitHeight)
    {
        bool landscape = s.Width >= s.Height; // square counts as landscape
        if (landscape && landscapeWidth is int lw)
            return new Size(lw, Math.Max(1, (int)Math.Round((double)s.Height * lw / s.Width)));
        if (!landscape && portraitHeight is int ph)
            return new Size(Math.Max(1, (int)Math.Round((double)s.Width * ph / s.Height)), ph);
        return s;
    }

    private async Task ResizeAllAsync()
    {
        if (_busy) return;
        FlushStraighten();
        int? land = ParsePixels(_allLandscape.Text, out var lw) ? lw : null;
        int? port = ParsePixels(_allPortrait.Text, out var ph) ? ph : null;

        var plan = _items.Where(i => i.IsLoaded)
            .Select(i => (Item: i, Target: TargetSize(i.Size, land, port)))
            .Where(p => p.Target != p.Item.Size)
            .ToList();
        if (plan.Count == 0)
        {
            MessageBox.Show(this, "No pictures need resizing for those sizes.", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var smaller = plan.Where(p => p.Target.Width > p.Item.Size.Width).ToList();
        if (smaller.Count > 0)
        {
            var details = string.Join("\n", smaller.Take(15).Select(p => $"{p.Item.DisplayName}  ({p.Item.Size.Width} × {p.Item.Size.Height})"));
            if (smaller.Count > 15) details += $"\n...and {smaller.Count - 15} more";
            var enlarge = new TaskDialogCommandLinkButton("Enlarge them to the new size", "They may look blurry.");
            var skip = new TaskDialogCommandLinkButton("Leave them at their current size", "Only larger pictures are made smaller.");
            var page = new TaskDialogPage
            {
                Caption = AppName,
                Heading = $"{smaller.Count} picture(s) are already smaller than the new size",
                Icon = TaskDialogIcon.Warning,
                Buttons = { skip, enlarge, TaskDialogButton.Cancel },
                DefaultButton = skip,
                Expander = new TaskDialogExpander(details) { CollapsedButtonText = "Show pictures", ExpandedButtonText = "Hide pictures", Expanded = smaller.Count <= 5 },
            };
            var result = TaskDialog.ShowDialog(this, page);
            if (result == skip) plan = plan.Except(smaller).ToList();
            else if (result != enlarge) return;
        }
        if (plan.Count == 0) { SetStatus("Nothing to resize."); return; }

        var targets = plan.ToDictionary(p => p.Item, p => p.Target);
        var current = Current;
        var errors = await RunBatchAsync("Resizing", plan.Select(p => p.Item).ToList(), item =>
        {
            var img = item.Image!;
            var size = targets[item];
            Bitmap result;
            lock (img) result = ImageOps.Resize(img, size.Width, size.Height);
            return () =>
            {
                item.ReplaceImage(result);
                if (item != current) item.ClearUndo(); // undo is only kept for the selected picture
                _carousel.Invalidate();
            };
        });
        ShowCurrent(resetView: false);
        SetStatus($"Resized {plan.Count - errors.Count} picture(s). Remember to save.");
        if (errors.Count > 0) ShowList("Some pictures could not be resized:", errors, MessageBoxIcon.Error);
    }

    // ---------- Panorama ----------

    /// <summary>
    /// Lets the user choose photos (from the carousel or uploaded) and their order, joins them, and adds
    /// the result to the carousel as a new, unsaved picture. The photos themselves are not changed.
    /// </summary>
    private async Task MakePanoramaAsync()
    {
        if (_busy || _viewer.CropMode || _viewer.OverlayMode) return;
        CancelModes();
        FlushStraighten();

        var carousel = _items.Where(i => i.IsLoaded && !i.IsRemoved).Select(PanoramaSource.FromItem).ToList();
        List<PanoramaSource> chosen, uploaded;
        bool trim, ok;
        using (var dlg = new PanoramaDialog(carousel, _lastFolder))
        {
            ok = dlg.ShowDialog(this) == DialogResult.OK;
            chosen = dlg.Ordered.ToList();
            uploaded = dlg.Uploaded.ToList();
            trim = dlg.TrimEdges;
            _lastFolder = dlg.LastFolder;
        }
        try
        {
            if (ok && chosen.Count >= 2) await BuildPanoramaAsync(chosen, trim);
        }
        finally
        {
            foreach (var u in uploaded) u.Dispose();
            GC.Collect();
            UpdateMemoryText();
        }
    }

    private async Task BuildPanoramaAsync(List<PanoramaSource> chosen, bool trim)
    {
        // Stitching needs a lot of memory for a while. If there isn't enough, blend at a smaller size.
        long inputPixels = chosen.Sum(s => (long)s.Pixels.Width * s.Pixels.Height);
        long need = inputPixels * (trim ? Panorama.BytesPerInputPixelTrimmed : Panorama.BytesPerInputPixel);
        long budget = Math.Min((long)(SystemMemory.AvailableBytes * UsableShareOfFree),
                               SystemMemory.CommitAvailableBytes - CommitReserve) - WorkingReserve;
        double megapixelsPerPhoto = 0; // full size
        if (need > budget)
        {
            megapixelsPerPhoto = inputPixels / (double)chosen.Count / 1e6 * Math.Max(0, (double)budget / need);
            if (megapixelsPerPhoto < 1)
            {
                MessageBox.Show(this, "There isn't enough free memory to make this panorama.\n\n" +
                    "Save and remove some pictures from the carousel, or close other programs, then try again.",
                    AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }

        _busy = true;
        UpdateUiState();
        _statusProgress.Style = ProgressBarStyle.Marquee;
        _statusProgress.Visible = true;
        SetStatus($"Making a panorama from {chosen.Count} photos: preparing the photos...");
        var progress = new Progress<string>(s => { if (_busy) SetStatus($"Making a panorama from {chosen.Count} photos: {s}"); });

        var photos = new List<Bitmap>();
        PanoramaResult? result = null;
        Bitmap? pano = null;
        try
        {
            result = await Task.Run(() =>
            {
                foreach (var s in chosen) photos.Add(s.RenderCopy()); // as they look now, edits included
                // The lens details of the first photo (they are normally all taken with the same settings).
                var focal = Panorama.FocalLengthPixels(chosen[0].Properties, photos[0].Size);
                return Panorama.Stitch(photos, trim, megapixelsPerPhoto, progress, focal);
            });
            pano = result.Bitmap;
        }
        catch (Exception ex)
        {
            ShowError("The panorama could not be made", ex);
        }
        finally
        {
            _busy = false;
            _statusProgress.Visible = false;
            _statusProgress.Style = ProgressBarStyle.Blocks;
            UpdateUiState();
        }

        try
        {
            if (result == null) { SetStatus("The panorama could not be made."); return; }
            if (pano == null)
            {
                TaskDialog.ShowDialog(this, new TaskDialogPage
                {
                    Caption = AppName,
                    Heading = "These photos couldn't be joined into a panorama",
                    Text = result.Problem,
                    Icon = TaskDialogIcon.Warning,
                    Buttons = { TaskDialogButton.OK },
                });
                SetStatus("No panorama was made.");
                return;
            }

            var item = AddNewPicture(pano, chosen[0], "panorama");
            pano = null; // owned by the new picture now
            var note = megapixelsPerPhoto > 0 ? " It was made smaller than full size to fit in the free memory." : "";
            if (result.Bitmap != null && result.Used.Count < chosen.Count)
            {
                var left = Enumerable.Range(0, chosen.Count).Except(result.Used).Select(i => chosen[i].Name).ToList();
                ShowList($"{left.Count} photo(s) couldn't be lined up with the others and were left out of the panorama. " +
                         "Either they don't overlap the others enough, or the camera was moved (not just turned) between shots:",
                         left, MessageBoxIcon.Information);
            }
            SetStatus($"Panorama \"{item.DisplayName}\" ({item.Size.Width} × {item.Size.Height}) added to the end of the carousel. " +
                      $"It isn't saved yet: use Save to keep it.{note}");
        }
        finally
        {
            pano?.Dispose();
            foreach (var p in photos) p.Dispose();
        }
    }

    /// <summary>
    /// Adds a picture made in ImageEdit to the end of the carousel and shows it. It is named after
    /// <paramref name="basedOn"/> (e.g. "IMG_5967 panorama.jpg") in the same folder, and isn't saved yet.
    /// </summary>
    private ImageItem AddNewPicture(Bitmap pixels, PanoramaSource basedOn, string suffix)
    {
        string baseName = $"{basedOn.BaseName} {suffix}";
        string path;
        for (int n = 1; ; n++)
        {
            path = Path.Combine(basedOn.Folder, (n == 1 ? baseName : $"{baseName} ({n})") + ".jpg");
            if (!File.Exists(path) && !_items.Any(i => string.Equals(i.TargetPath, path, StringComparison.OrdinalIgnoreCase) ||
                                                       string.Equals(i.FilePath, path, StringComparison.OrdinalIgnoreCase)))
                break;
        }

        // Keep the first photo's details (camera, date taken...); its size and thumbnail tags are dropped on saving.
        var item = new ImageItem(path, pixels, basedOn.Properties, ImageOps.CreateThumbnail(pixels, _carousel.ThumbPixels, null));
        _items.Add(item);
        _carousel.SetItems(_items);
        Navigate(_items.Count - 1, force: true);
        UpdateMemoryText();
        return item;
    }

    // ---------- Rename ----------

    /// <summary>Checks a new name for one picture. Returns why it can't be used, or null if it's fine.</summary>
    private string? CheckNewName(ImageItem item, string name)
    {
        if (!IsValidBaseName(name)) return "Please enter a valid file name. These characters are not allowed: \\ / : * ? \" < > |";
        var target = Path.Combine(item.Folder, name + item.Extension);
        bool sameFile = string.Equals(target, item.FilePath, StringComparison.OrdinalIgnoreCase);
        if (!sameFile && File.Exists(target)) return $"\"{name}{item.Extension}\" already exists in that folder.";
        if (_items.Any(o => o != item && string.Equals(o.TargetPath, target, StringComparison.OrdinalIgnoreCase)))
            return $"Another picture in the carousel is already called \"{name}{item.Extension}\".";
        return null;
    }

    /// <summary>Renames a picture (double-click on its name in the carousel) and saves it under the new name.</summary>
    private async Task RenameAndSaveAsync(ImageItem item, string name)
    {
        if (_busy || !item.IsLoaded || item.IsRemoved) return;
        name = name.Trim();
        if (string.Equals(name, Path.GetFileNameWithoutExtension(item.TargetPath), StringComparison.Ordinal)) return;
        var error = CheckNewName(item, name);
        if (error != null)
        {
            MessageBox.Show(this, error + "\n\nThe name was not changed.", AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (item == Current)
        {
            CancelModes();
            FlushStraighten();
        }

        var oldPending = item.PendingName;
        var oldManual = item.ManuallyRenamed;
        item.PendingName = string.Equals(name, item.BaseName, StringComparison.Ordinal) ? null : name;
        item.ManuallyRenamed = true;
        if (await SaveItemsAsync([item]))
        {
            SetStatus($"Renamed and saved as \"{item.FileName}\".");
        }
        else
        {
            item.PendingName = oldPending;
            item.ManuallyRenamed = oldManual;
            _carousel.Invalidate();
            UpdateInfo();
        }
    }

    /// <summary>Renames all pictures "name (1)", "name (2)"... and saves them. Returns false if cancelled.</summary>
    private async Task<bool> RenameAll()
    {
        if (_busy) return false;
        CancelModes();
        FlushStraighten();
        var targets = _items.Where(i => i.IsLoaded).ToList();
        if (targets.Count == 0) return false;

        var ext = Current?.Extension ?? targets[0].Extension;
        using (var dlg = new NameDialog("Rename all pictures",
                   $"New name for all {targets.Count} pictures (numbered in carousel order):", _lastRenameAll, "Rename all",
                   "Names that already exist are skipped. The files are renamed and saved straight away, including any edits - the originals are OVERWRITTEN and cannot be recovered.",
                   n => (true, $"e.g. \"{n} (1){ext}\", \"{n} (2){ext}\"...")))
        {
            if (dlg.ShowDialog(this) != DialogResult.OK) return false;
            _lastRenameAll = dlg.NameText;
        }
        var baseName = _lastRenameAll;

        var manual = targets.Where(i => i.ManuallyRenamed).ToList();
        if (manual.Count > 0)
        {
            var details = string.Join("\n", manual.Take(15).Select(i => i.DisplayName));
            if (manual.Count > 15) details += $"\n...and {manual.Count - 15} more";
            var renameToo = new TaskDialogCommandLinkButton("Rename them too", $"All {targets.Count} pictures are renamed to \"{baseName} (n)\".");
            var keep = new TaskDialogCommandLinkButton("Keep the names I gave them",
                $"Only the other {targets.Count - manual.Count} picture(s) are renamed.");
            var page = new TaskDialogPage
            {
                Caption = AppName,
                Heading = $"{manual.Count} picture(s) have already been renamed by hand",
                Text = "Do you want to rename them as well, or keep the names you gave them?",
                Icon = TaskDialogIcon.Warning,
                Buttons = { renameToo, keep, TaskDialogButton.Cancel },
                DefaultButton = keep,
                Expander = new TaskDialogExpander(details) { CollapsedButtonText = "Show pictures", ExpandedButtonText = "Hide pictures", Expanded = manual.Count <= 5 },
            };
            var result = TaskDialog.ShowDialog(this, page);
            if (result == keep) targets = targets.Except(manual).ToList();
            else if (result != renameToo) return false;
        }
        if (targets.Count == 0) return false;

        // Names held by pictures that keep their name can't be reused.
        var taken = _items.Except(targets).Select(i => i.TargetPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int counter = 1;
        foreach (var item in targets)
        {
            string name, target;
            do
            {
                name = $"{baseName} ({counter++})";
                target = Path.Combine(item.Folder, name + item.Extension);
            } while (taken.Contains(target) ||
                     (File.Exists(target) && !string.Equals(target, item.FilePath, StringComparison.OrdinalIgnoreCase)));
            taken.Add(target);
            item.PendingName = string.Equals(target, item.FilePath, StringComparison.Ordinal) ? null : name;
            item.ManuallyRenamed = false;
        }
        _carousel.Invalidate();

        // Save straight away, like renaming a single picture: each file is renamed (and any edits written).
        var toSave = targets.Where(i => i.IsDirty).ToList();
        if (toSave.Count == 0)
        {
            ShowCurrent(resetView: false);
            SetStatus("All the pictures already have those names.");
            return true;
        }
        bool ok = await SaveItemsAsync(toSave);
        ShowCurrent(resetView: false);
        SetStatus(ok
            ? $"Renamed and saved {toSave.Count} picture(s)."
            : $"Renamed and saved {toSave.Count - toSave.Count(i => i.IsDirty)} of {toSave.Count} picture(s). The others are listed in the error message.");
        return true;
    }


    // ---------- Undo / revert ----------

    private void Undo()
    {
        var item = Current;
        if (item is not { IsLoaded: true } || _busy || _viewer.CropMode || _viewer.OverlayMode) return;
        _straightenTimer.Stop();
        if (item.Undo()) AfterEdit(item, "Undone.");
        else SetStatus("Nothing to undo.");
    }

    private void Revert()
    {
        var item = Current;
        if (item is not { IsLoaded: true, IsNew: false } || _busy) return;
        if (item.IsDirty && MessageBox.Show(this, $"Discard all unsaved changes to \"{item.DisplayName}\" and reload it from disk?",
                AppName, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK)
            return;
        _straightenTimer.Stop();
        CancelModes();
        Cursor = Cursors.WaitCursor;
        try
        {
            var (bmp, props) = ImageIO.Load(item.FilePath);
            item.SetLoaded(bmp, props, ImageOps.CreateThumbnail(bmp, _carousel.ThumbPixels, null));
        }
        catch (Exception ex)
        {
            ShowError("The picture could not be reloaded", ex);
            return;
        }
        finally { Cursor = Cursors.Default; }
        ShowCurrent(resetView: true);
        _carousel.Invalidate();
        SetStatus("Reverted to the saved file.");
    }

    // =====================================================================
    // Saving - same rules as JpgResizer: the original file is always overwritten (never copied), and
    // renaming renames the file itself.
    // =====================================================================

    /// <summary>
    /// Saves one picture (carousel save icon, or Save > Save Current Image). A picture that has already been
    /// renamed is simply overwritten; otherwise the user chooses to overwrite it as it is, or rename it first.
    /// </summary>
    private async Task<bool> SaveItemAsync(ImageItem item)
    {
        if (_busy || !item.IsLoaded || item.IsRemoved) return false;
        if (item == Current)
        {
            CancelModes();
            FlushStraighten();
        }
        if (!item.IsDirty)
        {
            SetStatus($"\"{item.DisplayName}\" has no unsaved changes.");
            return true;
        }
        if (item.IsRenamed) return await SaveItemsAsync([item]);

        var overwrite = new TaskDialogCommandLinkButton($"Overwrite \"{item.FileName}\"",
            "Save the changes into the original file. The original cannot be recovered.");
        var rename = new TaskDialogCommandLinkButton("Rename and overwrite...",
            "Give the file a new name, then save the changes into it. The original cannot be recovered.");
        var page = new TaskDialogPage
        {
            Caption = AppName,
            Heading = $"Save \"{item.FileName}\"",
            Text = "The original file will be OVERWRITTEN. Do you want to keep its name or rename it?",
            Icon = TaskDialogIcon.Warning,
            Buttons = { overwrite, rename, TaskDialogButton.Cancel },
            DefaultButton = overwrite,
        };
        var result = TaskDialog.ShowDialog(this, page);
        if (result == overwrite) return await SaveItemsAsync([item]);
        if (result != rename) return false;

        string name;
        using (var dlg = new NameDialog("Rename and overwrite", $"New name for \"{item.FileName}\":", item.BaseName, "Rename && save",
                   "The file is renamed and the changes are saved into it.",
                   n => CheckNewName(item, n) is { } err ? (false, err) : (true, $"Will be saved as \"{n}{item.Extension}\"")))
        {
            if (dlg.ShowDialog(this) != DialogResult.OK) return false;
            name = dlg.NameText;
        }
        await RenameAndSaveAsync(item, name);
        return !item.IsDirty;
    }

    /// <summary>
    /// Saves every picture with changes, overwriting the files. If any still have their original names, asks
    /// whether to overwrite them as they are or to rename all first ("Rename all"). Pictures that have
    /// already been renamed are overwritten without asking.
    /// </summary>
    private async Task<bool> SaveAllAsync()
    {
        if (_busy) return false;
        CancelModes();
        FlushStraighten();
        var dirty = _items.Where(i => i.IsLoaded && i.IsDirty).ToList();
        if (dirty.Count == 0)
        {
            SetStatus("No pictures have unsaved changes.");
            return true;
        }

        var original = dirty.Where(i => !i.IsRenamed).ToList();
        if (original.Count == 0) return await SaveItemsAsync(dirty); // all renamed: overwrite without asking

        int renamed = dirty.Count - original.Count;
        var details = string.Join("\n", original.Take(15).Select(i => i.FileName));
        if (original.Count > 15) details += $"\n...and {original.Count - 15} more";
        var folders = string.Join("\n", dirty.Select(i => i.Folder).Distinct(StringComparer.OrdinalIgnoreCase).Take(5));
        var overwrite = new TaskDialogCommandLinkButton("Overwrite the files",
            $"Save the changes into the {dirty.Count} file(s), keeping their current names.");
        var rename = new TaskDialogCommandLinkButton("Rename all and overwrite...",
            "Rename all the pictures to \"name (1)\", \"name (2)\"..., then save the changes into them.");
        var page = new TaskDialogPage
        {
            Caption = AppName,
            Heading = $"Save {dirty.Count} picture(s)",
            Text = $"The original files in:\n\n{folders}\n\nwill be OVERWRITTEN and cannot be recovered." +
                   (renamed > 0 ? $"\n\n{renamed} picture(s) you have renamed will be saved under their new names." : ""),
            Icon = TaskDialogIcon.Warning,
            Buttons = { overwrite, rename, TaskDialogButton.Cancel },
            DefaultButton = overwrite,
            Expander = new TaskDialogExpander(details) { CollapsedButtonText = "Show pictures with their original names", ExpandedButtonText = "Hide pictures" },
        };
        var result = TaskDialog.ShowDialog(this, page);
        if (result == overwrite) return await SaveItemsAsync(dirty);
        if (result != rename) return false;

        if (!await RenameAll()) return false;
        // Anything Rename all didn't cover (e.g. hand-named pictures the user chose to keep) is saved too.
        var rest = _items.Where(i => i.IsLoaded && i.IsDirty).ToList();
        return rest.Count == 0 || await SaveItemsAsync(rest);
    }

    /// <summary>
    /// Writes pictures to disk, overwriting each one's file. A picture with a new name has its file renamed:
    /// the old name no longer exists afterwards. Returns true if all succeeded.
    /// </summary>
    private async Task<bool> SaveItemsAsync(IReadOnlyList<ImageItem> items)
    {
        var errors = await RunBatchAsync("Saving", items, item =>
        {
            string target = item.TargetPath;
            bool sameFile = string.Equals(target, item.FilePath, StringComparison.OrdinalIgnoreCase);
            if ((!sameFile || item.IsNew) && File.Exists(target)) // never overwrite another file
                throw new IOException($"\"{Path.GetFileName(target)}\" already exists. Rename the picture (double-click its name in the carousel) and save it again.");

            Bitmap? output = null;
            try
            {
                if (item.PixelsChanged)
                {
                    var img = item.Image!;
                    output = RenderForSave(img, item.Adjustment, item.Sharpen, item.IsPng);
                    ImageIO.Save(output, sameFile ? item.FilePath : target, item.IsPng, item.Properties);
                }

                if (!sameFile)
                {
                    if (item.IsNew) { }                             // nothing was saved under the old name
                    else if (output != null) File.Delete(item.FilePath); // new file written under the new name
                    else File.Move(item.FilePath, target);          // rename only: no re-compression
                }
                else if (!string.Equals(target, item.FilePath, StringComparison.Ordinal))
                {
                    File.Move(item.FilePath, target); // change of capitals only
                }
            }
            catch
            {
                output?.Dispose();
                throw;
            }

            var saved = output;
            return () =>
            {
                item.MarkSaved(saved, target);
                if (item == Current) ShowCurrent(resetView: false);
                _carousel.Invalidate();
            };
        });

        SetStatus($"Saved {items.Count - errors.Count} picture(s).");
        if (errors.Count > 0) ShowList("Some pictures could not be saved:", errors, MessageBoxIcon.Error);
        UpdateInfo();
        UpdateUiState();
        return errors.Count == 0;
    }

    // =====================================================================
    // Batch runner, messages, closing
    // =====================================================================

    /// <summary>
    /// Runs <paramref name="work"/> for each item on a background thread with a progress bar.
    /// The work returns an action that is then run on the UI thread to apply the result.
    /// </summary>
    private async Task<List<string>> RunBatchAsync(string verb, IReadOnlyList<ImageItem> items, Func<ImageItem, Action?> work)
    {
        _busy = true;
        UpdateUiState();
        _statusProgress.Maximum = Math.Max(1, items.Count);
        _statusProgress.Value = 0;
        _statusProgress.Visible = true;
        SetStatus($"{verb} 0 of {items.Count}...");

        var errors = new List<string>();
        var progress = new Progress<int>(n =>
        {
            _statusProgress.Value = Math.Min(n, _statusProgress.Maximum);
            SetStatus($"{verb} {n} of {items.Count}...");
        });

        await Task.Run(() =>
        {
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                try
                {
                    var apply = work(item);
                    if (apply != null) Invoke(apply);
                }
                catch (Exception ex)
                {
                    errors.Add($"{item.DisplayName}: {(ex is OutOfMemoryException ? "not enough memory" : ex.Message)}");
                }
                ((IProgress<int>)progress).Report(i + 1);
            }
        });

        _busy = false;
        _statusProgress.Visible = false;
        UpdateUiState();
        UpdateMemoryText();
        UpdateLoadProgress();
        return errors;
    }

    private void ShowList(string heading, IReadOnlyList<string> lines, MessageBoxIcon icon) =>
        MessageBox.Show(this, heading + "\n\n" + string.Join("\n", lines.Take(20)) +
            (lines.Count > 20 ? $"\n...and {lines.Count - 20} more" : ""), AppName, MessageBoxButtons.OK, icon);

    private void ShowError(string what, Exception ex) =>
        MessageBox.Show(this, $"{what}:\n\n{(ex is OutOfMemoryException ? "Not enough memory. Try removing some pictures from the carousel." : ex.Message)}",
            AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);

    private async void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_busy)
        {
            e.Cancel = true;
            MessageBox.Show(this, "Please wait for the current task to finish.", AppName);
            return;
        }
        if (_closeConfirmed) return;
        FlushStraighten();
        var dirty = _items.Where(i => i.IsLoaded && i.IsDirty).ToList();
        if (dirty.Count == 0) return;

        e.Cancel = true;
        var save = new TaskDialogButton("Save All");
        var discard = new TaskDialogButton("Don't save");
        var page = new TaskDialogPage
        {
            Caption = AppName,
            Heading = $"{dirty.Count} picture(s) have unsaved changes",
            Text = "Save them before closing?",
            Icon = TaskDialogIcon.Warning,
            Buttons = { save, discard, TaskDialogButton.Cancel },
            DefaultButton = save,
        };
        var result = TaskDialog.ShowDialog(this, page);
        if (result == discard)
        {
            _closeConfirmed = true;
            BeginInvoke(Close);
        }
        else if (result == save && await SaveAllAsync() && !_items.Any(i => i.IsLoaded && i.IsDirty))
        {
            _closeConfirmed = true;
            BeginInvoke(Close);
        }
    }
}
