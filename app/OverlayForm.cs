using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace ArabicScreenTranslator;

/// <summary>
/// طبقة شفافة فوق الشاشة. كل نص إنجليزي ينغطى بصندوق بنفس مكانه ومقاسه بالضبط، وترجمته داخله:
/// - المقاس ثابت على النص الأصلي: الخط يصغر عشان يناسب الصندوق بدل ما الصندوق يكبر ويغطي اللي حوله.
/// - نصين فوق بعض = ترجمتين فوق بعض، كل وحدة بمكان نصها.
/// - النص المتوسّط (مثل ترجمة الأفلام) يتوسّط، والباقي يمين.
/// - تظهر وتختفي بتلاشي سريع.
/// الماوس يعدّي من خلالها، وما تنقرأ بلقطات الشاشة.
/// </summary>
sealed class OverlayForm : Form
{
    sealed record Item(RectangleF Box, string Text, Font Font, bool Center);

    static readonly Color BoxColor = Color.FromArgb(255, 14, 16, 22);
    static readonly Color EdgeColor = Color.FromArgb(40, 255, 255, 255);
    const int FadeInMs = 40, FadeOutMs = 60;

    readonly Dictionary<int, Font> fonts = new();
    readonly System.Windows.Forms.Timer anim = new() { Interval = 15 };
    readonly Graphics measure = Graphics.FromImage(new Bitmap(1, 1));
    Bitmap? frame;
    Rectangle frameArea;                   // مستطيل الصناديق بس، مو المنطقة كاملة: أخف بكثير على الشاشة الكاملة
    Rectangle fullArea;
    Dictionary<(TextBlock, string), Item> arranged = new();
    float alpha, target;
    DateTime lastTick;

    public OverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        measure.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        anim.Tick += (_, _) => Step();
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

    protected override void OnPaintBackground(PaintEventArgs e) { }   // الرسم كله عبر UpdateLayeredWindow

    Font GetFont(int px)
    {
        if (!fonts.TryGetValue(px, out var f))
            fonts[px] = f = new Font("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel);
        return f;
    }

    static StringFormat Format(bool center) => new(StringFormatFlags.DirectionRightToLeft)
    {
        Alignment = center ? StringAlignment.Center : StringAlignment.Near,   // Near مع RTL = يمين
        LineAlignment = StringAlignment.Center,
        Trimming = StringTrimming.None,
    };

    SizeF Measure(string text, Font font, float width, bool center)
    {
        using var fmt = Format(center);
        return measure.MeasureString(text, font, new SizeF(width, 10000), fmt);
    }

    /// <summary>يرتّب الصناديق: كل ترجمة بمكان نصها ومقاسه.</summary>
    List<Item> Arrange(Rectangle area, IReadOnlyList<(TextBlock block, string text)> blocks)
    {
        var list = new List<Item>();
        var next = new Dictionary<(TextBlock, string), Item>();
        foreach (var (b, text) in blocks)
        {
            if (area == fullArea && arranged.TryGetValue((b, text), out var same))      // ما تغيّر
            {
                list.Add(next[(b, text)] = same);
                continue;
            }
            float lh = Math.Max(10, b.LineHeight);
            float padX = Math.Max(5, lh * 0.25f), padY = Math.Max(3, lh * 0.14f);
            var r = new RectangleF(b.Box.X - area.X - padX, b.Box.Y - area.Y - padY,
                                   b.Box.Width + padX * 2, b.Box.Height + padY * 2);

            // نص متوسّط بالمنطقة (ترجمة فيلم، عنوان) يتوسّط؛ غيره يمين
            float cx = r.X + r.Width / 2;
            bool center = Math.Abs(cx - area.Width / 2f) < area.Width * 0.08f;

            // الخط على قد سطر النص الأصلي، ويصغر لين يدخل الصندوق
            int px = Math.Clamp((int)Math.Round(lh * 1.0f), 12, 52);
            int minPx = Math.Max(11, (int)(px * 0.62f));
            Font font;
            SizeF size;
            while (true)
            {
                font = GetFont(px);
                size = Measure(text, font, r.Width - padX * 2, center);
                if ((size.Height <= r.Height - 2 && size.Width <= r.Width - padX * 2 + 1) || px <= minPx) break;
                px--;
            }
            // ما دخل حتى بأصغر خط: نوسّع بالعرض (من الوسط أو لجهة اليسار)، وآخر شي بالطول
            if (size.Height > r.Height - 2)
            {
                float need = Math.Min(area.Width, Math.Max(r.Width, r.Width * (size.Height / (r.Height - 2)) * 1.05f));
                float grow = need - r.Width;
                r = center ? new RectangleF(r.X - grow / 2, r.Y, need, r.Height)
                           : new RectangleF(r.Right - need, r.Y, need, r.Height);
                size = Measure(text, font, r.Width - padX * 2, center);
                if (size.Height > r.Height - 2) r.Height = size.Height + padY * 2;
            }
            // داخل حدود المنطقة
            if (r.X < 0) r.X = 0;
            if (r.Right > area.Width) r.X = Math.Max(0, area.Width - r.Width);
            if (r.Bottom > area.Height) r.Y = Math.Max(0, area.Height - r.Height);
            list.Add(next[(b, text)] = new Item(r, text, font, center));
        }
        arranged = next;
        fullArea = area;
        return list;
    }

    /// <param name="area">الجزء المرسوم، بالنسبة للمنطقة.</param>
    static Bitmap Draw(Rectangle area, List<Item> items)
    {
        var bmp = new Bitmap(Math.Max(1, area.Width), Math.Max(1, area.Height), PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.TranslateTransform(-area.X, -area.Y);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var fill = new SolidBrush(BoxColor);
        using var edge = new Pen(EdgeColor);
        foreach (var it in items)
        {
            float rad = Math.Min(8, it.Box.Height / 3);
            using var path = Rounded(it.Box, rad);
            g.FillPath(fill, path);
            g.DrawPath(edge, path);
            float padX = Math.Max(5, it.Font.Size * 0.28f);
            var rc = new RectangleF(it.Box.X + padX, it.Box.Y, it.Box.Width - padX * 2, it.Box.Height);
            using var fmt = Format(it.Center);
            g.DrawString(it.Text, it.Font, Brushes.White, rc, fmt);
        }
        return bmp;
    }

    static GraphicsPath Rounded(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        if (rad < 1) { p.AddRectangle(r); return p; }
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    /// <summary>يعرض الترجمات. يرجع كم صندوق انعرض.</summary>
    public int ShowBlocks(Rectangle area, IReadOnlyList<(TextBlock block, string text)> blocks)
    {
        var items = Arrange(area, blocks);
        if (items.Count == 0)
        {
            Clear();
            return 0;
        }
        var part = Rectangle.Inflate(Rectangle.Ceiling(items.Select(i => i.Box).Aggregate(RectangleF.Union)), 2, 2);
        var old = frame;
        frame = Draw(part, items);
        frameArea = part with { X = area.X + part.X, Y = area.Y + part.Y };
        old?.Dispose();
        // المكان والمقاس يتغيرون مع الرسم بنفس اللحظة (UpdateLayeredWindow)، فما تظهر الترجمة القديمة بمكان الجديدة
        if (!Visible) { alpha = 0; Bounds = frameArea; Show(); }
        Push();
        FadeTo(1);
        return items.Count;
    }

    /// <summary>يخفيها بتلاشي.</summary>
    public void Clear()
    {
        if (Visible) FadeTo(0);
    }

    /// <summary>صورة الطبقة الحالية (للفحص الذاتي).</summary>
    public Bitmap? Snapshot()
    {
        if (frame == null) return null;
        var bmp = new Bitmap(fullArea.Width, fullArea.Height);
        using var g = Graphics.FromImage(bmp);
        g.DrawImageUnscaled(frame, frameArea.X - fullArea.X, frameArea.Y - fullArea.Y);
        return bmp;
    }

    void FadeTo(float a)
    {
        target = a;
        if (alpha == target) { if (a == 0) Finish(); return; }
        lastTick = DateTime.UtcNow;
        anim.Start();
    }

    void Step()
    {
        var now = DateTime.UtcNow;
        float dt = (float)(now - lastTick).TotalMilliseconds;
        lastTick = now;
        alpha = target > alpha
            ? Math.Min(target, alpha + dt / FadeInMs)
            : Math.Max(target, alpha - dt / FadeOutMs);
        Push();
        if (alpha == target)
        {
            anim.Stop();
            if (target == 0) Finish();
        }
    }

    void Finish()
    {
        anim.Stop();
        Hide();
        frame?.Dispose();
        frame = null;
    }

    /// <summary>يرسم الصورة على الشاشة بشفافية حقيقية (كل بكسل بدرجته).</summary>
    void Push()
    {
        if (frame == null || !IsHandleCreated) return;
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen);
        IntPtr hbmp = frame.GetHbitmap(Color.FromArgb(0)), old = SelectObject(mem, hbmp);
        try
        {
            var size = new SIZE { cx = frame.Width, cy = frame.Height };
            var src = new POINT();
            var dst = new POINT { x = frameArea.X, y = frameArea.Y };
            var blend = new BLENDFUNCTION
            {
                BlendOp = 0, BlendFlags = 0, AlphaFormat = 1,      // AC_SRC_ALPHA
                SourceConstantAlpha = (byte)Math.Clamp((int)(alpha * 255), 0, 255),
            };
            UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
        }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(hbmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { anim.Dispose(); frame?.Dispose(); measure.Dispose(); }
        base.Dispose(disposing);
    }

    // ---------------- Win32 ----------------
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
}
