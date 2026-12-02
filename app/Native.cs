using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ArabicScreenTranslator;

static class Native
{
    public const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_NOREPEAT = 0x4000;
    public const int WM_HOTKEY = 0x0312;
    public const int WM_DPICHANGED = 0x02E0;
    public const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    // يخفي النافذة عن لقطات الشاشة: البرنامج ما يقرأ ترجمته هو أو لوحته بالغلط
    [DllImport("user32.dll")]
    public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
}

static class ScreenCapture
{
    public static Bitmap Grab(Rectangle area)
    {
        var bmp = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(area.Location, Point.Empty, area.Size, CopyPixelOperation.SourceCopy);
        return bmp;
    }

    /// <summary>صورة رمادية مصغّرة للمقارنة: هل تغيّر شي بالشاشة؟</summary>
    public static byte[] Thumb(Bitmap src)
    {
        const int W = 160, H = 90;
        using var small = new Bitmap(W, H, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.DrawImage(src, new Rectangle(0, 0, W, H));
        }
        var data = small.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var raw = new byte[data.Stride * H];
        Marshal.Copy(data.Scan0, raw, 0, raw.Length);
        small.UnlockBits(data);
        var t = new byte[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                t[y * W + x] = raw[y * data.Stride + x * 4 + 1];   // القناة الخضراء تكفي
        return t;
    }

    public static bool Changed(byte[]? a, byte[] b)
    {
        if (a == null || a.Length != b.Length) return true;
        int diff = 0;
        for (int i = 0; i < a.Length; i++)
            if (Math.Abs(a[i] - b[i]) > 18 && ++diff >= 3) return true;
        return false;
    }
}
