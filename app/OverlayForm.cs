namespace ArabicScreenTranslator;

/// <summary>طبقة شفافة فوق الشاشة: صندوق داكن فوق كل نص إنجليزي وترجمته العربية فيه. الماوس يعدّي منها.</summary>
sealed class OverlayForm : Form
{
    sealed record Item(Rectangle Box, string Text, Font Font, Size TextSize);

    static readonly Color Key = Color.FromArgb(255, 0, 255);
    static readonly Color BoxColor = Color.FromArgb(18, 20, 28);
    static readonly Color BorderColor = Color.FromArgb(60, 66, 84);
    const TextFormatFlags Flags = TextFormatFlags.RightToLeft | TextFormatFlags.Right | TextFormatFlags.WordBreak
                                  | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl;

    readonly Dictionary<int, Font> fonts = new();
    List<Item> items = new();

    public OverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Key;
        TransparencyKey = Key;
        DoubleBuffered = true;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // TRANSPARENT (الماوس يعدّي) | LAYERED | TOOLWINDOW | NOACTIVATE | TOPMOST
            cp.ExStyle |= 0x20 | 0x80000 | 0x80 | 0x08000000 | 0x8;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_DPICHANGED) return;      // نحافظ على الحجم بالبكسل بالضبط
        base.WndProc(ref m);
    }

    Font GetFont(int px)
    {
        if (!fonts.TryGetValue(px, out var f))
            fonts[px] = f = new Font("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel);
        return f;
    }

    public int ShowBlocks(Rectangle area, IReadOnlyList<TextBlock> blocks, IReadOnlyList<string?> translations)
    {
        var list = new List<Item>();
        for (int i = 0; i < blocks.Count; i++)
        {
            var text = translations[i];
            if (string.IsNullOrWhiteSpace(text)) continue;
            var b = blocks[i];
            var r = Rectangle.Round(new RectangleF(b.Box.X - area.X, b.Box.Y - area.Y, b.Box.Width, b.Box.Height));
            r.Inflate(6, 4);

            int basePx = Math.Clamp((int)Math.Round(b.LineHeight * 0.95f), 13, 46);
            int minPx = Math.Max(12, (int)(basePx * 0.72f));
            int w = Math.Max(r.Width, basePx * 7);
            int px = basePx;
            Font font;
            Size size;
            while (true)
            {
                font = GetFont(px);
                size = TextRenderer.MeasureText(text, font, new Size(w - 10, int.MaxValue), Flags);
                if (size.Height + 8 <= r.Height || px <= minPx) break;
                px--;
            }
            int h = Math.Max(r.Height, size.Height + 8);
            var box = new Rectangle(r.Right - w, r.Y, w, h);     // RTL: نثبت الطرف اليمين
            if (box.X < 0) box.X = 0;
            if (box.Right > area.Width) box.X = Math.Max(0, area.Width - w);
            if (box.Bottom > area.Height) box.Y = Math.Max(0, area.Height - h);
            list.Add(new Item(box, text, font, size));
        }

        items = list;
        if (Bounds != area) Bounds = area;
        if (!Visible) Show();
        if (Bounds != area) Bounds = area;
        Invalidate();
        return list.Count;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        using var fill = new SolidBrush(BoxColor);
        using var pen = new Pen(BorderColor);
        foreach (var it in items)
        {
            g.FillRectangle(fill, it.Box);
            g.DrawRectangle(pen, it.Box.X, it.Box.Y, it.Box.Width - 1, it.Box.Height - 1);
            int top = it.Box.Y + Math.Max(4, (it.Box.Height - it.TextSize.Height) / 2);
            var rc = new Rectangle(it.Box.X + 5, top, it.Box.Width - 10, it.Box.Bottom - top);
            TextRenderer.DrawText(g, it.Text, it.Font, rc, Color.White, BoxColor, Flags);
        }
    }
}
