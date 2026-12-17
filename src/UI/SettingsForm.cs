namespace CodexCursor;

internal sealed class SettingsForm : Form
{
    private readonly Settings _s;
    private readonly Action<Settings> _apply;
    private readonly PictureBox _preview;
    private readonly Button _colorButton;

    public SettingsForm(Settings s, Action<Settings> apply)
    {
        _s = s;
        _apply = apply;
        Text = "Codex Cursor - Settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);
        ShowInTaskbar = true;

        var table = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, Dock = DockStyle.Fill };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        AddSlider(table, "Size", 50, 300, (int)(s.Size * 100), v => s.Size = v / 100.0, v => $"{v}%");
        AddSlider(table, "Glow strength", 0, 200, (int)(s.Glow * 100), v => s.Glow = v / 100.0, v => $"{v}%");
        AddSlider(table, "Animation speed", 25, 300, (int)(s.Speed * 100), v => s.Speed = v / 100.0, v => $"{v}%");
        AddSlider(table, "Tilt / stretch", 0, 100, (int)(s.Motion * 100), v => s.Motion = v / 100.0, v => $"{v}%");
        AddSlider(table, "Glide smoothing", 0, 100, (int)(s.Smoothing * 100), v => s.Smoothing = v / 100.0, v => v == 0 ? "off" : $"{v}%");

        table.Controls.Add(new Label { Text = "Colour", AutoSize = true, Anchor = AnchorStyles.Left });
        _colorButton = new Button { Text = s.Color, AutoSize = true, Anchor = AnchorStyles.Left };
        _colorButton.Click += (_, _) => PickColor();
        var reset = new Button { Text = "Codex blue", AutoSize = true };
        reset.Click += (_, _) => { s.Color = "#339CFF"; Changed(); };
        var colorRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        colorRow.Controls.Add(_colorButton);
        colorRow.Controls.Add(reset);
        table.Controls.Add(colorRow);
        table.SetColumnSpan(colorRow, 2);

        var trail = new CheckBox { Text = "Motion trail / blur when moving fast", Checked = s.Trail, AutoSize = true };
        trail.CheckedChanged += (_, _) => { s.Trail = trail.Checked; Changed(); };
        table.Controls.Add(new Label());
        table.Controls.Add(trail);
        table.SetColumnSpan(trail, 2);

        var hand = new CheckBox { Text = "Codex-style hand over links", Checked = s.ReplaceHand, AutoSize = true };
        hand.CheckedChanged += (_, _) => { s.ReplaceHand = hand.Checked; Changed(); };
        table.Controls.Add(new Label());
        table.Controls.Add(hand);
        table.SetColumnSpan(hand, 2);

        _preview = new PictureBox { Size = new Size(Px(160), Px(160)), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.FromArgb(40, 40, 44) };
        var note = new Label
        {
            Text = "Emergency off: Ctrl+Alt+Shift+C\nText, resize and busy cursors stay native.",
            AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 8, 3, 3),
        };
        var close = new Button { Text = "Close", AutoSize = true, Anchor = AnchorStyles.Right };
        close.Click += (_, _) => Close();

        var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        var top = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        top.Controls.Add(table);
        top.Controls.Add(_preview);
        root.Controls.Add(top);
        root.Controls.Add(note);
        root.Controls.Add(close);
        Controls.Add(root);
        AcceptButton = close;
        UpdatePreview();
    }

    private int Px(int v) => v * DeviceDpi / 96;

    private void AddSlider(TableLayoutPanel t, string label, int min, int max, int value, Action<int> set, Func<int, string> fmt)
    {
        var l = new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left };
        var tb = new TrackBar { Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), TickStyle = TickStyle.None, Width = Px(240), LargeChange = 10, SmallChange = 5, Anchor = AnchorStyles.Left };
        var v = new Label { Text = fmt(tb.Value), AutoSize = true, Anchor = AnchorStyles.Left, MinimumSize = new Size(Px(44), 0) };
        tb.ValueChanged += (_, _) => { set(tb.Value); v.Text = fmt(tb.Value); Changed(); };
        t.Controls.Add(l);
        t.Controls.Add(tb);
        t.Controls.Add(v);
    }

    private void PickColor()
    {
        using var dlg = new ColorDialog { FullOpen = true, Color = ColorTranslator.FromHtml(_s.Color) };
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            _s.Color = $"#{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}";
            Changed();
        }
    }

    private void Changed()
    {
        _colorButton.Text = _s.Color;
        _apply(_s.Clone());
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        var old = _preview.Image;
        using var full = Overlay.Preview(378, _s);
        var crop = new Bitmap(160, 160);
        using (var g = Graphics.FromImage(crop))
        {
            g.Clear(_preview.BackColor);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.DrawImage(full, new Rectangle(0, 0, 160, 160), new Rectangle(3 * 38, 3 * 38, 3 * 50, 3 * 50), GraphicsUnit.Pixel);
        }
        _preview.Image = crop;
        old?.Dispose();
    }
}
