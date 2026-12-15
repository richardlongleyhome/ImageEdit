using System.Drawing;

namespace ImageEdit;

/// <summary>
/// A scrolling panel that does not jump on its own. A normal AutoScroll panel scrolls the focused
/// control back into view whenever its layout changes (e.g. when a label's text updates), which
/// made the side panel snap away from where the user had scrolled.
/// </summary>
public sealed class StableScrollPanel : Panel
{
    protected override Point ScrollToControl(Control activeControl) => DisplayRectangle.Location;
}

/// <summary>
/// Number box whose arrows (and mouse wheel) move to the next/previous multiple of the increment,
/// so 0.2 goes up to 0.5 and down to 0.0, rather than to 0.7 / -0.3. Typed values are kept as entered.
/// </summary>
public sealed class SnapUpDown : NumericUpDown
{
    public override void UpButton()
    {
        if (UserEdit) ValidateEditText();
        var next = Math.Floor(Value / Increment) * Increment + Increment;
        Value = Math.Min(Maximum, next);
    }

    public override void DownButton()
    {
        if (UserEdit) ValidateEditText();
        var prev = Math.Ceiling(Value / Increment) * Increment - Increment;
        Value = Math.Max(Minimum, prev);
    }
}

/// <summary>
/// Asks for a file name (without extension). <c>check</c> returns (ok, message): the message is shown
/// under the box - an example when ok, or the reason when not.
/// </summary>
public sealed class NameDialog : Form
{
    private readonly TextBox _name = new() { Width = 320 };
    private readonly Label _message = new() { AutoSize = true, Margin = new Padding(3, 2, 3, 10), MaximumSize = new Size(340, 0) };
    private readonly Button _ok = new() { AutoSize = true, DialogResult = DialogResult.OK, MinimumSize = new Size(100, 30) };
    private readonly Func<string, (bool Ok, string Message)> _check;

    public NameDialog(string title, string prompt, string initial, string okText, string? note,
        Func<string, (bool Ok, string Message)> check)
    {
        _check = check;
        Text = title;
        _ok.Text = okText;
        Font = new Font("Segoe UI", 9.5f);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);

        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel, MinimumSize = new Size(90, 30) };
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, Margin = new Padding(0) };
        buttons.Controls.AddRange([cancel, _ok]);

        var layout = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Dock = DockStyle.Fill };
        layout.Controls.Add(new Label { Text = prompt, AutoSize = true, Margin = new Padding(3, 0, 3, 6), MaximumSize = new Size(340, 0) });
        layout.Controls.Add(_name);
        layout.Controls.Add(_message);
        if (note != null)
            layout.Controls.Add(new Label { Text = note, AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 0, 3, 12), MaximumSize = new Size(340, 0) });
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = _ok;
        CancelButton = cancel;

        _name.TextChanged += (_, _) => Validate();
        _name.Text = initial;
        Shown += (_, _) => { _name.Focus(); _name.SelectAll(); };
        Validate();
    }

    public string NameText => _name.Text.Trim();

    public static bool IsValidBaseName(string name) =>
        name.Trim().Length > 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !name.Trim().EndsWith('.');

    private new void Validate()
    {
        (bool ok, string message) = IsValidBaseName(_name.Text)
            ? _check(NameText)
            : (false, _name.Text.Trim().Length == 0 ? "" : "These characters are not allowed: \\ / : * ? \" < > |");
        _ok.Enabled = ok;
        _name.BackColor = ok || _name.Text.Length == 0 ? SystemColors.Window : Color.MistyRose;
        _message.ForeColor = ok ? SystemColors.GrayText : Color.Firebrick;
        _message.Text = message;
    }
}

/// <summary>
/// Makes a combo box list the installed fonts, each name drawn in its own font so they are easy to tell apart.
/// Symbol fonts (whose letters are pictures) show a sample in the font, then the name in plain text.
/// </summary>
public static class FontList
{
    private static readonly Dictionary<string, Font?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static void Attach(ComboBox box, float sampleSize = 12f)
    {
        box.DrawMode = DrawMode.OwnerDrawFixed;
        box.ItemHeight = (int)(sampleSize * 2.1f);
        box.DropDownHeight = box.ItemHeight * 16;
        box.DropDownWidth = 340;
        box.MaxDropDownItems = 16;
        foreach (var family in FontFamily.Families)
            if (family.IsStyleAvailable(FontStyle.Regular) || family.IsStyleAvailable(FontStyle.Bold))
                box.Items.Add(family.Name);

        box.DrawItem += (_, e) =>
        {
            e.DrawBackground();
            if (e.Index < 0) return;
            var name = box.Items[e.Index] as string ?? "";
            bool selected = (e.State & DrawItemState.Selected) != 0;
            var fore = selected ? SystemColors.HighlightText : SystemColors.ControlText;
            var grey = selected ? SystemColors.HighlightText : SystemColors.GrayText;
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
            var r = Rectangle.Inflate(e.Bounds, -3, 0);
            var sample = SampleFont(name, sampleSize);
            if (sample == null)
                TextRenderer.DrawText(e.Graphics, name, box.Font, r, fore, flags);
            else if (IsSymbolFont(name))
            {
                // A sample of its symbols, then the readable name.
                const string symbols = "ABCabc";
                var w = TextRenderer.MeasureText(e.Graphics, symbols, sample, r.Size, flags).Width;
                TextRenderer.DrawText(e.Graphics, symbols, sample, r, fore, flags);
                TextRenderer.DrawText(e.Graphics, name, box.Font, new Rectangle(r.X + w + 6, r.Y, r.Width - w - 6, r.Height), grey, flags);
            }
            else
                TextRenderer.DrawText(e.Graphics, name, sample, r, fore, flags);
            e.DrawFocusRectangle();
        };
    }

    private static Font? SampleFont(string name, float size)
    {
        if (Cache.TryGetValue(name, out var f)) return f;
        try
        {
            using var family = new FontFamily(name);
            f = new Font(family, size, TextOverlay.StyleFor(family, false, false));
        }
        catch { f = null; }
        Cache[name] = f;
        return f;
    }

    /// <summary>Fonts whose letters are symbols, judged by name and by the font's own symbol flag.</summary>
    private static bool IsSymbolFont(string name)
    {
        string[] known = ["Wingdings", "Webdings", "Symbol", "Marlett", "MT Extra", "MDL2", "Fluent Icons", "Bookshelf Symbol", "Segoe UI Emoji", "Segoe UI Symbol"];
        if (known.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase))) return true;
        var font = SampleFont(name, 12f);
        return font != null && font.GdiCharSet == 2; // SYMBOL_CHARSET
    }
}

/// <summary>A grid of colour swatches, with a "More colours..." button for any other colour.</summary>
public sealed class ColourPalette : Control
{
    private static readonly Color[] Colours =
    [
        Color.White, Color.FromArgb(230, 230, 230), Color.FromArgb(160, 160, 160), Color.FromArgb(100, 100, 100), Color.FromArgb(50, 50, 50), Color.Black,
        Color.FromArgb(255, 205, 210), Color.FromArgb(244, 67, 54), Color.FromArgb(183, 28, 28), Color.FromArgb(255, 224, 178), Color.FromArgb(255, 152, 0), Color.FromArgb(230, 81, 0),
        Color.FromArgb(255, 249, 196), Color.FromArgb(255, 235, 59), Color.FromArgb(245, 197, 24), Color.FromArgb(200, 230, 201), Color.FromArgb(76, 175, 80), Color.FromArgb(27, 94, 32),
        Color.FromArgb(187, 222, 251), Color.FromArgb(33, 150, 243), Color.FromArgb(13, 71, 161), Color.FromArgb(225, 190, 231), Color.FromArgb(156, 39, 176), Color.FromArgb(74, 20, 140),
    ];
    private const int Columns = 6, Cell = 26, Gap = 4;
    private int _hover = -1;
    private readonly Button _more = new() { Text = "More colours...", AutoSize = true };

    /// <summary>Raised with the colour picked (from the grid or the colour dialog).</summary>
    public event EventHandler<Color>? ColourPicked;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color Selected { get; set; } = Color.White;

    public ColourPalette()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        int rows = (Colours.Length + Columns - 1) / Columns;
        Size = new Size(Gap + Columns * (Cell + Gap), Gap + rows * (Cell + Gap) + 34);
        _more.Location = new Point(Gap, Gap + rows * (Cell + Gap));
        _more.Click += (_, _) =>
        {
            using var dlg = new ColorDialog { Color = Selected, FullOpen = true, AnyColor = true };
            // The palette sits in a drop-down that closes when the dialog takes focus, so remember the owner first.
            (Parent as ToolStripDropDown)?.Close(); // close the palette first so the dialog is not hidden behind it
            var owner = Form.ActiveForm;
            if (dlg.ShowDialog(owner) == DialogResult.OK) Pick(dlg.Color);
        };
        Controls.Add(_more);
    }

    private Rectangle CellRect(int i) => new(Gap + i % Columns * (Cell + Gap), Gap + i / Columns * (Cell + Gap), Cell, Cell);

    private int HitTest(Point p)
    {
        for (int i = 0; i < Colours.Length; i++) if (CellRect(i).Contains(p)) return i;
        return -1;
    }

    private void Pick(Color c)
    {
        Selected = c;
        Invalidate();
        ColourPicked?.Invoke(this, c);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(SystemColors.Window);
        for (int i = 0; i < Colours.Length; i++)
        {
            var r = CellRect(i);
            using (var b = new SolidBrush(Colours[i])) g.FillRectangle(b, r);
            bool chosen = Colours[i].ToArgb() == Selected.ToArgb();
            using var pen = new Pen(chosen ? SystemColors.Highlight : i == _hover ? SystemColors.ControlDarkDark : Color.FromArgb(180, 180, 180), chosen ? 3 : 1);
            g.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int h = HitTest(e.Location);
        if (h != _hover) { _hover = h; Invalidate(); }
        Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        Invalidate();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        int i = HitTest(e.Location);
        if (i >= 0) Pick(Colours[i]);
    }
}
