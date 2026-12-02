using System.Text;

namespace ArabicScreenTranslator;

/// <summary>
/// فحص ذاتي: ArabicScreenTranslator.exe --selftest [مجلد]
/// يفتح نافذة فيها نص إنجليزي، يقرأها ويترجمها، ويحفظ تقرير + صورة الطبقة العربية.
/// </summary>
static class SelfTest
{
    const string Sample =
        "Welcome back, traveler! Your journey continues in the northern mountains.\n\n" +
        "Press F to open the door and collect the package before the storm arrives.\n\n" +
        "Settings      Load Game      Quit to Desktop\n\n" +
        "The village elder has been waiting for you since dawn. He says the bridge\n" +
        "was destroyed last night, and nobody knows who did it.";

    public static void Run(string outDir, string[] args)
    {
        Directory.CreateDirectory(outDir);
        if (args.Contains("--start"))     // صورة نافذة الاختيار
        {
            var sc = new StartChoiceForm(true);
            sc.Shown += (_, _) =>
            {
                using var b = new Bitmap(sc.Width, sc.Height);
                sc.DrawToBitmap(b, new Rectangle(0, 0, sc.Width, sc.Height));
                b.Save(Path.Combine(outDir, "start.png"));
                sc.BeginInvoke(sc.Close);
            };
            Application.Run(sc);
            return;
        }
        if (args.Contains("--panel"))       // صورة لوحة التحكم (هي مخفية عن لقطات الشاشة)
        {
            var main = new MainForm(askOnStart: false);
            main.Shown += (_, _) =>
            {
                using var bmp = new Bitmap(main.Width, main.Height);
                main.DrawToBitmap(bmp, new Rectangle(0, 0, main.Width, main.Height));
                bmp.Save(Path.Combine(outDir, "panel.png"));
                main.BeginInvoke(main.Quit);
            };
            Application.Run(main);
            return;
        }
        var report = new StringBuilder();
        var form = new Form
        {
            Text = "Self test", FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(80, 80, 1100, 460), BackColor = Color.FromArgb(30, 34, 44), TopMost = true,
        };
        form.Controls.Add(new Label
        {
            Text = Sample, Dock = DockStyle.Fill, ForeColor = Color.White, Padding = new Padding(30),
            Font = new Font("Segoe UI", 18f, GraphicsUnit.Pixel),
        });
        form.Shown += async (_, _) =>
        {
            try
            {
                await Task.Delay(500);
                var area = form.Bounds;
                var ocr = new OcrService();
                var tr = new TranslationService();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                using var shot = ScreenCapture.Grab(area);
                var lines = await ocr.ReadAsync(shot, area.Location);
                var blocks = TextGrouping.Group(lines);
                report.AppendLine($"OCR lines: {lines.Count}, blocks: {blocks.Count}, ocr {sw.ElapsedMilliseconds}ms");
                sw.Restart();
                var res = await tr.TranslateAsync(blocks.Select(b => b.Text).ToList(), CancellationToken.None);
                report.AppendLine($"translate {sw.ElapsedMilliseconds}ms, missing {res.Count(r => r == null)} {tr.Note}");
                for (int i = 0; i < blocks.Count; i++)
                    report.AppendLine($"[{blocks[i].Box}] {blocks[i].Text}\n    => {res[i]}");

                if (args.Contains("--fake"))      // لفحص الرسم فقط لما الترجمة مو متاحة
                {
                    string[] demo =
                    {
                        "أهلًا بعودتك أيها المسافر! رحلتك تستمر في الجبال الشمالية.",
                        "اضغط F لفتح الباب واستلام الطرد قبل وصول العاصفة.",
                        "الإعدادات   تحميل اللعبة   الخروج إلى سطح المكتب",
                        "شيخ القرية ينتظرك من الفجر. يقول إن الجسر (Bridge 2) انهدم البارحة، ولا أحد يعرف مين سواها.",
                    };
                    res = res.Select((r, i) => r ?? demo[i % demo.Length]).ToArray();
                }
                var overlay = new OverlayForm();
                int shown = overlay.ShowBlocks(area, blocks, res);
                report.AppendLine($"overlay boxes: {shown}");
                await Task.Delay(400);
                using (var bmp = new Bitmap(area.Width, area.Height))
                {
                    using (var g = Graphics.FromImage(bmp)) g.DrawImage(shot, 0, 0);
                    using var ov = new Bitmap(area.Width, area.Height);
                    overlay.DrawToBitmap(ov, new Rectangle(0, 0, area.Width, area.Height));
                    ov.MakeTransparent(Color.FromArgb(255, 0, 255));
                    using (var g = Graphics.FromImage(bmp)) g.DrawImage(ov, 0, 0);
                    bmp.Save(Path.Combine(outDir, "overlay.png"));
                }

                // الطبقة لازم ما تنقرأ: نعيد القراءة والنص الإنجليزي لازم يبقى نفسه
                using var again = ScreenCapture.Grab(area);
                var blocks2 = TextGrouping.Group(await ocr.ReadAsync(again, area.Location));
                bool same = blocks2.Select(b => b.Text).SequenceEqual(blocks.Select(b => b.Text));
                report.AppendLine($"overlay excluded from capture: {same} ({blocks2.Count} blocks on re-read)");
                overlay.Close();
            }
            catch (Exception ex)
            {
                report.AppendLine("ERROR: " + ex);
            }
            File.WriteAllText(Path.Combine(outDir, "report.txt"), report.ToString(), Encoding.UTF8);
            form.Close();
        };
        Application.Run(form);
    }
}
