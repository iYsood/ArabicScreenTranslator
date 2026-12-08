using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using WinLanguage = Windows.Globalization.Language;

namespace ArabicScreenTranslator;

/// <summary>سطر نص بإحداثيات الشاشة.</summary>
sealed class Line
{
    public string Text = "";
    public float X0, Y0, X1, Y1;
    public float LH;                       // ارتفاع السطر
}

/// <summary>جملة أو فقرة كاملة (عدة أسطر) تنترجم مع بعض.</summary>
sealed record TextBlock(string Text, RectangleF Box, float LineHeight);

sealed class OcrService
{
    readonly OcrEngine engine;

    public OcrService()
    {
        engine = OcrEngine.TryCreateFromLanguage(new WinLanguage("en-US"))
                 ?? OcrEngine.TryCreateFromUserProfileLanguages()
                 ?? throw new InvalidOperationException(
                     "Windows OCR غير متوفر. ثبّت حزمة اللغة English من إعدادات ويندوز ← الوقت واللغة.");
    }

    /// <summary>المناطق الصغيرة نكبّرها: Windows OCR يقرأ الخط الصغير أدق بكثير بعد التكبير.</summary>
    public static float ScaleFor(Size size)
    {
        int side = Math.Max(size.Width, size.Height);
        float scale = side < 1600 ? Math.Min(3f, 1600f / side) : 1f;
        return Math.Min(scale, OcrEngine.MaxImageDimension / (float)side);
    }

    public Task<List<Line>> ReadAsync(Bitmap shot, Point origin) => ReadAsync(shot, origin, ScaleFor(shot.Size));

    public async Task<List<Line>> ReadAsync(Bitmap shot, Point origin, float scale)
    {
        Bitmap src = shot;
        if (Math.Abs(scale - 1f) > 0.05f)
        {
            src = new Bitmap((int)(shot.Width * scale), (int)(shot.Height * scale), PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(src);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(shot, new Rectangle(0, 0, src.Width, src.Height));
        }
        else scale = 1f;

        OcrResult result;
        try
        {
            using var sb = ToSoftwareBitmap(src);
            result = await engine.RecognizeAsync(sb);
        }
        finally
        {
            if (!ReferenceEquals(src, shot)) src.Dispose();
        }

        var lines = new List<Line>();
        foreach (var ln in result.Lines)
        {
            // نقسم السطر إذا فيه فراغ كبير بين كلماته (أعمدة أو أزرار مختلفة)
            var seg = new List<(string t, float x, float y, float w, float h)>();
            foreach (var wd in ln.Words)
            {
                var r = wd.BoundingRect;
                var cur = (wd.Text, (float)(r.X / scale) + origin.X, (float)(r.Y / scale) + origin.Y,
                           (float)(r.Width / scale), (float)(r.Height / scale));
                if (seg.Count > 0)
                {
                    var p = seg[^1];
                    float gap = cur.Item2 - (p.x + p.w);
                    if (gap > Math.Max(p.h, cur.Item5) * 3.6f)
                    {
                        lines.Add(MakeLine(seg));
                        seg.Clear();
                    }
                }
                seg.Add(cur);
            }
            if (seg.Count > 0) lines.Add(MakeLine(seg));
        }
        return lines;
    }

    // OCR يقرأ 10 أحيانًا IO أو lO. رقم فيه I أو l أو O نرجعه رقم (O2 وأمثالها تبقى)
    static readonly Regex Number = new(@"(?<![\w/])(?:[Il]O|(?=[IlO\d]*\d)[Il\d][IlO\d]+)(?![\w/])", RegexOptions.Compiled);

    public static string FixNumbers(string s) =>
        Number.Replace(s, m => m.Value.Replace('I', '1').Replace('l', '1').Replace('O', '0'));

    static Line MakeLine(List<(string t, float x, float y, float w, float h)> words)
    {
        var l = new Line
        {
            Text = FixNumbers(string.Join(" ", words.Select(w => w.t))),
            X0 = words.Min(w => w.x),
            Y0 = words.Min(w => w.y),
            X1 = words.Max(w => w.x + w.w),
            Y1 = words.Max(w => w.y + w.h),
        };
        l.LH = l.Y1 - l.Y0;
        return l;
    }

    static SoftwareBitmap ToSoftwareBitmap(Bitmap b)
    {
        var data = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[data.Stride * b.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            using var writer = new DataWriter();
            writer.WriteBytes(bytes);
            return SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(), BitmapPixelFormat.Bgra8,
                b.Width, b.Height, BitmapAlphaMode.Ignore);
        }
        finally
        {
            b.UnlockBits(data);
        }
    }
}

/// <summary>يجمع الأسطر لجمل كاملة عشان تنترجم بمعناها مو كلمة كلمة.</summary>
static class TextGrouping
{
    static readonly Regex English = new("[A-Za-z]{2}", RegexOptions.Compiled);
    static readonly Regex Arabic = new("[؀-ۿ]", RegexOptions.Compiled);
    static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
    const string SentEnd = ".!?:;>»\"”)";

    public static List<TextBlock> Group(List<Line> raw)
    {
        var lines = MergeRows(raw, 3.6f).OrderBy(l => l.Y0).ThenBy(l => l.X0).ToList();
        var blocks = new List<(List<Line> lines, float x0, float y0, float x1, float y1)>();

        foreach (var ln in lines)
        {
            bool placed = false;
            for (int i = blocks.Count - 1; i >= Math.Max(0, blocks.Count - 8); i--)
            {
                var b = blocks[i];
                var last = b.lines[^1];
                float gap = ln.Y0 - last.Y1;
                if (!(gap >= -3 && gap < last.LH)) continue;
                float ratio = ln.LH / Math.Max(1, last.LH);
                if (!(ratio > 0.72f && ratio < 1.38f)) continue;
                float overlap = Math.Min(ln.X1, b.x1) - Math.Max(ln.X0, b.x0);
                if (overlap <= 0) continue;
                bool leftAligned = Math.Abs(ln.X0 - b.x0) < last.LH * 1.5f;
                bool centered = Math.Abs((ln.X0 + ln.X1) / 2 - (b.x0 + b.x1) / 2) < last.LH * 2;
                if (!(leftAligned || centered)) continue;

                string prev = last.Text.TrimEnd(), next = ln.Text.TrimStart();
                bool ends = prev.Length > 0 && SentEnd.Contains(prev[^1]);
                bool continues = next.Length > 0 && (char.IsLower(next[0]) || ",;-–(".Contains(next[0]))
                                 || prev.Length > 0 && ",-–".Contains(prev[^1]);
                bool longPrev = Words(prev) >= 4;
                if (continues || (longPrev && !ends) || (longPrev && ends && Words(next) >= 4))
                {
                    b.lines.Add(ln);
                    blocks[i] = (b.lines, Math.Min(b.x0, ln.X0), b.y0, Math.Max(b.x1, ln.X1), Math.Max(b.y1, ln.Y1));
                    placed = true;
                    break;
                }
            }
            if (!placed) blocks.Add((new List<Line> { ln }, ln.X0, ln.Y0, ln.X1, ln.Y1));
        }

        var outList = new List<TextBlock>();
        foreach (var b in blocks)
        {
            string text = Spaces.Replace(string.Join(" ", b.lines.Select(l => l.Text)), " ").Trim();
            if (!English.IsMatch(text) || Arabic.Matches(text).Count > text.Length / 3) continue;
            outList.Add(new TextBlock(text, RectangleF.FromLTRB(b.x0, b.y0, b.x1, b.y1), b.lines.Average(l => l.LH)));
        }
        return outList;
    }

    static int Words(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>يجمع القطع اللي على نفس السطر (OCR أحيانًا يقسم السطر الواحد).</summary>
    static List<Line> MergeRows(List<Line> lines, float gapFactor)
    {
        var sorted = lines.OrderBy(l => (l.Y0 + l.Y1) / 2).ThenBy(l => l.X0).ToList();
        var rows = new List<(Line row, List<Line> parts)>();
        foreach (var ln in sorted)
        {
            int target = -1;
            for (int i = rows.Count - 1; i >= Math.Max(0, rows.Count - 8); i--)
            {
                var r = rows[i].row;
                float ov = Math.Min(r.Y1, ln.Y1) - Math.Max(r.Y0, ln.Y0);
                if (ov >= 0.5f * Math.Min(r.LH, ln.LH))
                {
                    float gap = Math.Max(ln.X0 - r.X1, r.X0 - ln.X1);
                    if (gap <= gapFactor * Math.Max(r.LH, ln.LH)) { target = i; break; }
                }
            }
            if (target < 0)
            {
                var copy = new Line { Text = ln.Text, X0 = ln.X0, Y0 = ln.Y0, X1 = ln.X1, Y1 = ln.Y1, LH = ln.LH };
                rows.Add((copy, new List<Line> { ln }));
            }
            else
            {
                var (r, parts) = rows[target];
                parts.Add(ln);
                r.X0 = Math.Min(r.X0, ln.X0); r.X1 = Math.Max(r.X1, ln.X1);
                r.Y0 = Math.Min(r.Y0, ln.Y0); r.Y1 = Math.Max(r.Y1, ln.Y1);
                r.LH = Math.Max(r.LH, ln.LH);
            }
        }
        foreach (var (r, parts) in rows)
            r.Text = string.Join(" ", parts.OrderBy(p => p.X0).Select(p => p.Text));
        return rows.Select(r => r.row).ToList();
    }
}
