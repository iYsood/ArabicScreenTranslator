namespace ArabicScreenTranslator;

/// <summary>شاشة مجمّدة معتمة: اسحب بالماوس لتحديد منطقة الترجمة.</summary>
sealed class RegionSelector : Form
{
    readonly Bitmap shot, dimmed;
    readonly Rectangle virtualScreen;
    Point start;
    Rectangle sel;
    bool dragging;

    public Rectangle? Result { get; private set; }

    public RegionSelector()
    {
        virtualScreen = SystemInformation.VirtualScreen;
        shot = ScreenCapture.Grab(virtualScreen);
        dimmed = new Bitmap(shot);
        using (var g = Graphics.FromImage(dimmed))
        using (var b = new SolidBrush(Color.FromArgb(140, 0, 0, 0)))
            g.FillRectangle(b, 0, 0, dimmed.Width, dimmed.Height);

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        Cursor = Cursors.Cross;
        Bounds = virtualScreen;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_DPICHANGED) return;
        base.WndProc(ref m);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Bounds = virtualScreen;
        Activate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.DrawImage(dimmed, e.ClipRectangle, e.ClipRectangle, GraphicsUnit.Pixel);
        if (sel.Width > 0 && sel.Height > 0)
        {
            g.DrawImage(shot, sel, sel, GraphicsUnit.Pixel);
            using var pen = new Pen(Color.FromArgb(96, 165, 250), 2);
            g.DrawRectangle(pen, sel);
        }

        // التلميح فوق الشاشة اللي فيها الماوس
        var scr = Screen.FromPoint(Cursor.Position).Bounds;
        var hint = new Rectangle(scr.X - virtualScreen.X + scr.Width / 2 - 260, scr.Y - virtualScreen.Y + 24, 520, 44);
        using (var bg = new SolidBrush(Color.FromArgb(28, 32, 48)))
            g.FillRectangle(bg, hint);
        using var font = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        TextRenderer.DrawText(g, "اسحب بالماوس على المكان اللي تبي تترجمه  •  Esc للإلغاء", font, hint, Color.White,
            TextFormatFlags.RightToLeft | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        dragging = true;
        start = e.Location;
        sel = Rectangle.Empty;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!dragging) return;
        var old = sel;
        sel = Rectangle.FromLTRB(Math.Min(start.X, e.X), Math.Min(start.Y, e.Y), Math.Max(start.X, e.X), Math.Max(start.Y, e.Y));
        var dirty = Rectangle.Union(old, sel);
        dirty.Inflate(4, 4);
        Invalidate(dirty);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (!dragging) return;
        dragging = false;
        if (sel.Width >= 12 && sel.Height >= 8)
        {
            Result = new Rectangle(sel.X + virtualScreen.X, sel.Y + virtualScreen.Y, sel.Width, sel.Height);
            DialogResult = DialogResult.OK;
        }
        else
        {
            sel = Rectangle.Empty;
            Invalidate();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) DialogResult = DialogResult.Cancel;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            shot.Dispose();
            dimmed.Dispose();
        }
        base.Dispose(disposing);
    }
}
