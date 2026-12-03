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

    /// <summary>يحاكي فيلم: سطر ترجمة يتغير، ونقيس من تغيّره لين تظهر ترجمته بالترجمة المباشرة.</summary>
    static void RunLatency(string outDir)
    {
        string[] lines =
        {
            "I told you not to come back here.",
            "Where is the money, Frank?",
            "We have to leave before sunrise.",
            "I told you not to come back here!",      // نفس الأولى بعلامة مختلفة: لازم تكون فورية من الذاكرة
            "Nobody knows what happened that night.",
            "Get in the car. Now!",
        };
        var report = new StringBuilder();
        var scr = Screen.PrimaryScreen!.Bounds;
        var sub = new Form
        {
            FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, TopMost = true,
            Bounds = new Rectangle(scr.X + scr.Width / 2 - 600, scr.Bottom - 260, 1200, 110), BackColor = Color.Black,
        };
        var label = new Label
        {
            Dock = DockStyle.Fill, ForeColor = Color.White, TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI", 34f, FontStyle.Bold, GraphicsUnit.Pixel), Text = "",
        };
        sub.Controls.Add(label);
        var main = new MainForm(askOnStart: false);
        _ = main.Handle;
        var sw = new System.Diagnostics.Stopwatch();
        TaskCompletionSource? shown = null;
        main.Rendered += tr => { if (tr.Any(t => !string.IsNullOrWhiteSpace(t))) shown?.TrySetResult(); };

        sub.Shown += async (_, _) =>
        {
            try
            {
                var w = System.Diagnostics.Stopwatch.StartNew();
                await main.EnginesReady;
                report.AppendLine($"engines ready (incl. Claude warm-up) {w.ElapsedMilliseconds}ms");
                main.StartLive(sub.Bounds);
                foreach (var text in lines)
                {
                    shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    label.Text = text;
                    label.Refresh();
                    sw.Restart();
                    var done = await Task.WhenAny(shown.Task, Task.Delay(20000));
                    report.AppendLine(done == shown.Task
                        ? $"{sw.ElapsedMilliseconds,6} ms  {text}   [{main.Translator.LastTiming}]"
                        : $"  TIMEOUT  {text}");
                    await Task.Delay(1200);
                }
            }
            catch (Exception ex) { report.AppendLine("ERROR: " + ex); }
            File.WriteAllText(Path.Combine(outDir, "latency.txt"), report.ToString(), Encoding.UTF8);
            main.Quit();
        };
        Application.Run(sub);
    }

    public static void Run(string outDir, string[] args)
    {
        Directory.CreateDirectory(outDir);
        if (args.Contains("--local"))
        {
            var rep = new StringBuilder();
            var lt = new LocalTranslator();
            var w = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                lt.Load();
                rep.AppendLine($"load {w.ElapsedMilliseconds}ms state={lt.State}");
                foreach (var s in new[]
                {
                    "I told you not to come back here.", "Where is the money, Frank?",
                    "We have to leave before sunrise.", "Nobody knows what happened that night.",
                    "Get in the car. Now!", "Press F to open the door.", "Settings", "Load Game",
                    "The village elder has been waiting for you since dawn. He says the bridge was destroyed last night.",
                })
                {
                    w.Restart();
                    var r = lt.Translate(s);
                    rep.AppendLine($"{w.ElapsedMilliseconds,5}ms  {s}  =>  {r}");
                }
            }
            catch (Exception ex) { rep.AppendLine("ERROR " + ex); }
            File.WriteAllText(Path.Combine(outDir, "local.txt"), rep.ToString(), Encoding.UTF8);
            return;
        }
        if (args.Contains("--latency"))
        {
            RunLatency(outDir);
            return;
        }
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
        if (args.Contains("--subtitle"))      // مثل ترجمة فيلم: سطرين بالوسط على خلفية فاتحة
        {
            form.Bounds = new Rectangle(80, 80, 1040, 200);
            form.BackColor = Color.FromArgb(225, 220, 212);
            form.Controls.Add(new Label
            {
                Text = "In Italian: Yo! Hey, hey! Alex! Come here, come here!\nWell...", Dock = DockStyle.Fill,
                ForeColor = Color.Black, TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 30f, FontStyle.Bold, GraphicsUnit.Pixel),
            });
        }
        else form.Controls.Add(new Label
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
                await tr.Local.EnsureLoadedAsync();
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
                    using var ov = overlay.Snapshot();
                    if (ov != null) using (var g = Graphics.FromImage(bmp)) g.DrawImage(ov, 0, 0);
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
