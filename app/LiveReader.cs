using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ArabicScreenTranslator;

/// <summary>
/// يراقب منطقة من الشاشة: يلقط بسرعة، يحدد الجزء اللي تغيّر، ويقرأ هالجزء بس.
/// </summary>
sealed class LiveReader : IDisposable
{
    const int Tile = 32;                   // نقارن الشاشة مربعات ٣٢×٣٢
    const int Margin = 48;                 // هامش حول اللي تغيّر عشان ما نقص حروف
    static readonly TimeSpan FullEvery = TimeSpan.FromSeconds(2);

    readonly OcrService ocr;
    readonly Rectangle area;
    readonly Bitmap shot;
    readonly Graphics canvas;
    readonly float scale;
    byte[] current, read;                  // آخر لقطة، واللقطة اللي انقرأت
    bool first = true, partial;
    DateTime fullAt;
    List<Line> lines = new();

    public LiveReader(OcrService ocr, Rectangle area)
    {
        this.ocr = ocr;
        this.area = area;
        shot = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb);
        canvas = Graphics.FromImage(shot);
        current = new byte[area.Width * area.Height * 4];
        read = new byte[current.Length];
        scale = OcrService.ScaleFor(area.Size);       // ثابت، عشان القراءة الجزئية تطلع مثل الكاملة
    }

    /// <summary>يلقط الشاشة ويرجع الجزء اللي تغيّر من آخر قراءة (فاضي = ما تغيّر شي).</summary>
    public Rectangle Capture()
    {
        canvas.CopyFromScreen(area.Location, Point.Empty, area.Size, CopyPixelOperation.SourceCopy);
        var d = shot.LockBits(new Rectangle(Point.Empty, area.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        Marshal.Copy(d.Scan0, current, 0, current.Length);
        shot.UnlockBits(d);
        if (first) return area;

        int x0 = int.MaxValue, y0 = 0, x1 = 0, y1 = -1, cols = (area.Width + Tile - 1) / Tile;
        var counts = new int[cols];
        for (int ty = 0; ty < area.Height; ty += Tile)
        {
            Array.Clear(counts);
            int bottom = Math.Min(area.Height, ty + Tile);
            for (int y = ty; y < bottom; y += 2)
            {
                var a = MemoryMarshal.Cast<byte, uint>(current.AsSpan(y * area.Width * 4, area.Width * 4));
                var b = MemoryMarshal.Cast<byte, uint>(read.AsSpan(y * area.Width * 4, area.Width * 4));
                if (a.SequenceEqual(b)) continue;
                for (int x = 0; x < a.Length; x += 2)      // القناة الخضراء تكفي
                    if (a[x] != b[x] && Math.Abs((int)(a[x] >> 8 & 255) - (int)(b[x] >> 8 & 255)) > 18) counts[x / Tile]++;
            }
            for (int c = 0; c < cols; c++)
            {
                if (counts[c] < 3) continue;
                if (y1 < 0) y0 = ty;
                y1 = bottom;
                x0 = Math.Min(x0, c * Tile);
                x1 = Math.Max(x1, Math.Min(area.Width, (c + 1) * Tile));
            }
        }
        return y1 < 0 ? Rectangle.Empty : new Rectangle(area.X + x0, area.Y + y0, x1 - x0, y1 - y0);
    }

    /// <summary>بعد قراءات جزئية نقرأ المنطقة كاملة مرة، تصلّح أي شي فات.</summary>
    public bool FullDue => partial && DateTime.UtcNow - fullAt > FullEvery;

    /// <summary>يقرأ آخر لقطة. dirty فاضي = المنطقة كاملة.</summary>
    public async Task<List<TextBlock>> ReadAsync(Rectangle dirty)
    {
        var crop = area;
        if (!first && !dirty.IsEmpty && !FullDue)
        {
            crop = Rectangle.Inflate(dirty, Margin, Margin);
            // أي سطر يلمس الجزء المتغير نقرأه كامل
            for (bool grew = true; grew;)
            {
                grew = false;
                foreach (var l in lines)
                {
                    var r = Rectangle.Inflate(Rectangle.Round(Box(l)), Margin / 4, Margin / 4);
                    if (!r.IntersectsWith(crop) || crop.Contains(r)) continue;
                    crop = Rectangle.Union(crop, r);
                    grew = true;
                }
            }
            crop.Intersect(area);
            if ((long)crop.Width * crop.Height > (long)area.Width * area.Height * 6 / 10) crop = area;
        }

        (current, read) = (read, current);
        first = false;
        if (crop == area)
        {
            lines = await ocr.ReadAsync(shot, area.Location, scale);
            partial = false;
            fullAt = DateTime.UtcNow;
        }
        else
        {
            using var part = shot.Clone(new Rectangle(crop.X - area.X, crop.Y - area.Y, crop.Width, crop.Height), shot.PixelFormat);
            var fresh = await ocr.ReadAsync(part, crop.Location, scale);
            lines = lines.Where(l => !Box(l).IntersectsWith(crop)).Concat(fresh).ToList();
            partial = true;
        }
        return TextGrouping.Group(lines);
    }

    static RectangleF Box(Line l) => RectangleF.FromLTRB(l.X0, l.Y0, l.X1, l.Y1);

    public void Dispose()
    {
        canvas.Dispose();
        shot.Dispose();
    }
}
