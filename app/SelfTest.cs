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

    /// <summary>
    /// يحاكي فيلم ولعبة بالترجمة المباشرة، ويقيس من تغيّر النص لين تظهر ترجمته هو (مو ترجمة غيره):
    /// خلفية ثابتة، خلفية متحركة، جمل متشابهة، نص ينكتب حرف حرف، ونص يتحرك.
    /// </summary>
    static void RunLatency(string outDir, bool full)
    {
        string[] lines =
        {
            "I told you not to come back here.",
            "Where is the money, Frank?",
            "We have to leave before sunrise.",
            "Nobody knows what happened that night.",
            "He is now here with the others.",
            "He is not here with the others.",
            "You have reached level 10 today.",
            "You have reached level 11 today.",
            "The door to the castle is locked",
            "The door to the castle is unlocked",
            "Get in the car. Now!",
        };
        var report = new StringBuilder();
        var scr = Screen.PrimaryScreen!.Bounds;
        var sub = new MovieForm
        {
            FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, TopMost = true,
            Bounds = full ? scr : new Rectangle(scr.X + scr.Width / 2 - 1000, scr.Bottom - 560, 2000, 500),
        };
        var main = new MainForm(askOnStart: false);
        _ = main.Handle;
        main.Translator.Choice = EngineChoice.Local;
        IReadOnlyList<(TextBlock block, string text)> now = Array.Empty<(TextBlock, string)>();
        var log = new List<(long at, string src)>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        main.Rendered += items =>
        {
            now = items;
            log.Add((sw.ElapsedMilliseconds, string.Join(" | ", items.Select(i => i.block.Text))));
        };

        // ينتظر لين تظهر ترجمة هذا النص بالذات
        async Task<long> WaitFor(string text)
        {
            var key = TextMatch.Norm(text);
            while (sw.ElapsedMilliseconds < 5000)
            {
                if (now.Any(i => TextMatch.Same(TextMatch.Norm(i.block.Text), key))) return sw.ElapsedMilliseconds;
                await Task.Delay(1);
            }
            return -1;
        }

        async Task Scene(string name, bool moving)
        {
            sub.Moving = moving;
            var times = new List<long>();
            report.AppendLine($"\n== {name}");
            foreach (var text in lines)
            {
                log.Clear();
                sub.Say(text);
                sw.Restart();
                long ms = await WaitFor(text);
                await Task.Delay(700);
                report.AppendLine($"{ms,6} ms  {text}  =>  {string.Join(" | ", now.Select(i => i.text))}   ({log.Count} renders)");
                // أي شي ظهر بعدها غير هالجملة = لخبطة
                foreach (var (at, src) in log.Where(l => ms >= 0 && l.at > ms && !TextMatch.Same(TextMatch.Norm(l.src), TextMatch.Norm(text))))
                    report.AppendLine($"          !! {at} ms: [{src}]");
                times.Add(ms < 0 ? 5000 : ms);
            }
            times.Sort();
            report.AppendLine($"median {times[times.Count / 2]} ms, worst {times[^1]} ms");
        }

        sub.Shown += async (_, _) =>
        {
            try
            {
                while (!main.Translator.Local.Ready) await Task.Delay(50);
                await Task.Delay(500);
                using (var reader = new LiveReader(new OcrService(), sub.Bounds))
                {
                    sub.Say(lines[0]);
                    await Task.Delay(100);
                    for (int i = 0; i < 3; i++)
                    {
                        sw.Restart(); var d = reader.Capture(); long cap = sw.ElapsedMilliseconds;
                        sw.Restart(); await reader.ReadAsync(Rectangle.Empty);
                        report.AppendLine($"capture+diff {cap}ms, full OCR {sw.ElapsedMilliseconds}ms, dirty {d}");
                    }
                }
                sub.Say("");
                main.StartLive(sub.Bounds);
                await Task.Delay(500);
                await Scene("static background", false);
                main.Translator.ForgetAll();
                await Scene("moving background", true);
                await Scene("moving background, cached", true);
                sub.Moving = false;

                report.AppendLine("\n== typewriter (30 ms/char)");
                const string typed = "The village elder has been waiting for you since dawn, my friend.";
                sub.LeftAligned = true;
                sub.Say("");
                await Task.Delay(500);
                log.Clear();
                sw.Restart();
                for (int i = 1; i <= typed.Length; i++) { sub.Say(typed[..i]); await Task.Delay(30); }
                long typedAt = sw.ElapsedMilliseconds;
                long seen = await WaitFor(typed);
                report.AppendLine($"shown {seen - typedAt} ms after last char; partial renders: " +
                    log.Count(l => l.src.Length > 0 && l.at < seen) + "  " + string.Join(" || ", log.Select(l => $"{l.at}: {l.src}")));

                report.AppendLine("\n== moved text: box must follow");
                await Task.Delay(400);
                RectangleF Where() => now.Select(i => i.block).FirstOrDefault(b => b.Text.StartsWith("The village"))?.Box ?? default;
                var before = Where();
                sub.OffsetY = -120;
                sw.Restart();
                sub.Invalidate();
                while (sw.ElapsedMilliseconds < 2000 && Math.Abs(Where().Y - before.Y + 120) > 8) await Task.Delay(1);
                report.AppendLine($"{sw.ElapsedMilliseconds} ms  {before} -> {Where()}");

                report.AppendLine("\n== text removed: overlay must clear");
                sw.Restart();
                sub.Say("");
                while (sw.ElapsedMilliseconds < 2000 && now.Count > 0) await Task.Delay(1);
                report.AppendLine($"{sw.ElapsedMilliseconds} ms");
            }
            catch (Exception ex) { report.AppendLine("ERROR: " + ex); }
            File.WriteAllText(Path.Combine(outDir, "latency.txt"), report.ToString(), Encoding.UTF8);
            main.Quit();
        };
        Application.Run(sub);
    }

    /// <summary>شاشة فيلم وهمية: سطر ترجمة فوق خلفية ثابتة أو متحركة.</summary>
    sealed class MovieForm : Form
    {
        public bool Moving, LeftAligned;
        public int OffsetY;
        string text = "";
        int frame;
        readonly System.Windows.Forms.Timer timer = new() { Interval = 33 };

        public MovieForm()
        {
            DoubleBuffered = true;
            timer.Tick += (_, _) => { if (Moving) { frame++; Invalidate(); } };
            timer.Start();
        }

        public void Say(string s) { text = s; Refresh(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Color.FromArgb(40, 44, 52));
            if (Moving)
                for (int i = 0; i < 14; i++)
                {
                    using var b = new SolidBrush(Color.FromArgb(60 + i * 9, 50 + i * 5, 110 - i * 5));
                    g.FillEllipse(b, (i * 211 + frame * (5 + i)) % (Width + 300) - 300, (i * 67) % Height - 60, 280, 200);
                }
            using var f = new Font("Segoe UI", 42f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var path = new System.Drawing.Drawing2D.GraphicsPath();
            using var fmt = new StringFormat { Alignment = LeftAligned ? StringAlignment.Near : StringAlignment.Center };
            path.AddString(text, f.FontFamily, (int)f.Style, 42f, new RectangleF(60, Height - 160 + OffsetY, Width - 120, 80), fmt);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var pen = new Pen(Color.Black, 5) { LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
            g.DrawPath(pen, path);
            g.FillPath(Brushes.White, path);
        }
    }

    /// <summary>فحص منطق المطابقة والتتبع بدون شاشة.</summary>
    static string RunLogic()
    {
        var rep = new StringBuilder();
        int failed = 0;
        void Check(string name, bool ok) { if (!ok) failed++; rep.AppendLine((ok ? "ok    " : "FAIL  ") + name); }
        var local = new LocalTranslator();
        local.Load();
        TextMatch.Knows = local.Knows;
        bool Same(string a, string b) => TextMatch.Same(TextMatch.Norm(a), TextMatch.Norm(b));
        Check("punctuation", Same("I told you not to come back.", "I told you not to come back!"));
        Check("ocr digit in word", Same("Welcome to the village.", "Welcome to the vil1age."));
        Check("ocr typo", Same("Where is the money, Frank?", "Where is tbe money, Frank?"));
        Check("missing space", Same("Come to the village now", "Come to thevillage now"));
        Check("now/not differ", !Same("He is now here.", "He is not here."));
        Check("numbers differ", !Same("You reached level 10 today", "You reached level 11 today"));
        Check("locked/unlocked differ", !Same("The door to the castle is locked", "The door to the castle is unlocked"));
        Check("he/she differ", !Same("I think he is right here", "I think she is right here"));
        Check("question differs", !Same("You killed him last night.", "You killed him last night?"));

        Check("IO read as 10", OcrService.FixNumbers("level IO, l2 I5O") == "level 10, 12 150");
        Check("words kept", OcrService.FixNumbers("I/O port, O2, I, Ill, IOU") == "I/O port, O2, I, Ill, IOU");

        var t0 = DateTime.UtcNow;
        TextBlock B(string s, float x = 100, float y = 100) => new(s, new RectangleF(x, y, s.Length * 15, 30), 30);
        TextTracker Seen(string s)
        {
            var k = new TextTracker();
            k.Update(new[] { B(s) }, t0);
            k.Done(k.Tracks[0], s, "ترجمة", t0);
            k.Update(new[] { B(s) }, t0);
            return k;
        }
        var tr = Seen("Welcome to the village");
        tr.Update(new[] { B("Welcome to the vil1age") }, t0);
        Check("misread keeps translation", tr.Visible(t0.AddSeconds(1)).Count == 1 && tr.Pending(t0).Count == 0);
        tr.Update(Array.Empty<TextBlock>(), t0);
        Check("one missed read does not blink", tr.Visible(t0.AddSeconds(1)).Count == 1 && tr.NeedsReread);
        tr.Update(Array.Empty<TextBlock>(), t0);
        Check("second missed read clears", tr.Visible(t0.AddSeconds(1)).Count == 0 && tr.Tracks.Count == 0);

        tr = Seen("Where is the money, Frank");
        tr.Update(new[] { B("We have to leave now") }, t0);
        Check("replaced text clears at once", tr.Visible(t0.AddSeconds(1)).Count == 0 && tr.Pending(t0).Count == 1);

        tr = Seen("You reached level 10 today");
        tr.Update(new[] { B("You reached level 11 today") }, t0);
        tr.Confirm(Rectangle.Empty);
        Check("changed number retranslates", tr.Pending(t0).Count == 1);

        tr = Seen("We have to leave before sunrise");
        for (int i = 0; i < 4; i++) tr.Update(new[] { B("We have to leave before sunrise") }, t0);
        for (int i = 0; i < 2; i++) tr.Update(new[] { B("We have to leave before surprise") }, t0);
        Check("brief misread over video ignored", tr.Pending(t0).Count == 0);

        tr = new TextTracker();
        const string typing = "The village elder has been waiting for you since dawn";
        for (int i = 1; i <= typing.Length; i++) tr.Update(new[] { B(typing[..i]) }, t0);
        Check("long typing still waits", tr.Pending(t0).Count == 0 && tr.Tracks.Count == 1 && tr.Tracks[0].Text == typing);

        tr = Seen("Welcome to the village");
        tr.Update(new[] { B("Welcome to the village", 100, 400) }, t0);
        Check("moved text moves box", tr.Visible(t0.AddSeconds(1))[0].block.Box.Y == 400);

        tr = new TextTracker();
        tr.Update(new[] { B("The vil") }, t0);
        var work = tr.Tracks[0].Work = new CancellationTokenSource();
        tr.Update(new[] { B("The village el") }, t0);
        Check("typing cancels partial and waits", work.IsCancellationRequested && tr.Pending(t0).Count == 0);
        Check("typing done translates", tr.Pending(t0 + TextTracker.Settle).Count == 1);

        tr = new TextTracker();
        tr.Update(new[] { B("Load Game"), B("Settings", 100, 200) }, t0);
        work = new CancellationTokenSource();
        foreach (var t in tr.Tracks) t.Work = work;
        tr.Update(new[] { B("Load Game"), B("Quit now", 100, 200) }, t0);
        Check("batch survives one text leaving", !work.IsCancellationRequested);
        tr.Clear();
        Check("batch cancelled when all leave", work.IsCancellationRequested);
        rep.AppendLine($"{failed} failed");
        return rep.ToString();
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
                    var r = lt.TranslateAsync(new[] { s }, CancellationToken.None).GetAwaiter().GetResult()?[0];
                    rep.AppendLine($"{w.ElapsedMilliseconds,5}ms  {s}  =>  {r}");
                }
                rep.AppendLine($"memory {Environment.WorkingSet >> 20} MB");
            }
            catch (Exception ex) { rep.AppendLine("ERROR " + ex); }
            File.WriteAllText(Path.Combine(outDir, "local.txt"), rep.ToString(), Encoding.UTF8);
            return;
        }
        if (args.Contains("--logic"))
        {
            File.WriteAllText(Path.Combine(outDir, "logic.txt"), RunLogic(), Encoding.UTF8);
            return;
        }
        if (args.Contains("--latency"))
        {
            RunLatency(outDir, args.Contains("--full"));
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
                int shown = overlay.ShowBlocks(area, blocks.Zip(res).Where(x => x.Second != null).Select(x => (x.First, x.Second!)).ToList());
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
