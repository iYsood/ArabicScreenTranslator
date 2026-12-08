namespace ArabicScreenTranslator;

/// <summary>لوحة التحكم + الاختصارات + أيقونة جنب الساعة + تشغيل الترجمة.</summary>
sealed class MainForm : Form
{
    const int HK_FULL = 1, HK_REGION = 2, HK_LAST = 3, HK_LIVE = 4, HK_PANEL = 5, HK_QUIT = 6, HK_ESC = 7, HK_ENGINE = 8;

    static readonly Color Bg = Color.FromArgb(14, 16, 22);
    static readonly Color Card = Color.FromArgb(28, 32, 48);
    static readonly Color Fg = Color.FromArgb(238, 240, 246);
    static readonly Color Muted = Color.FromArgb(138, 146, 168);
    static readonly Color Green = Color.FromArgb(34, 197, 94);

    readonly OverlayForm overlay = new();
    readonly TranslationService translator;
    readonly Settings settings = Settings.Load();
    readonly NotifyIcon tray;
    readonly Label status, engine;
    readonly CheckBox live;
    readonly Button btnLast;
    readonly RadioButton[] engineButtons;
    readonly ToolStripMenuItem[] engineMenu;
    OcrService? ocr;

    CancellationTokenSource? cts;
    Rectangle area;
    bool areaIsFull;
    volatile bool continuous;
    bool exiting, escRegistered, trayHintShown;
    bool askOnStart, firstShow = true;

    public MainForm(bool askOnStart = true)
    {
        this.askOnStart = askOnStart;
        translator = new TranslationService { Choice = settings.Engine };
        Text = "مترجم الشاشة";
        RightToLeft = RightToLeft.Yes;
        RightToLeftLayout = true;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Bg;
        ForeColor = Fg;
        Font = new Font("Segoe UI", 10f);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Icon = MakeIcon();

        var root = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
            Padding = new Padding(18, 14, 18, 14), BackColor = Bg,
        };
        Controls.Add(root);

        root.Controls.Add(new Label
        {
            Text = "مترجم الشاشة", Font = new Font("Segoe UI", 16f, FontStyle.Bold), AutoSize = true,
            ForeColor = Fg, Margin = new Padding(0, 0, 0, 2),
        });
        root.Controls.Add(new Label
        {
            Text = "يقرأ النص الإنجليزي من الشاشة ويعرض ترجمته بالعربي فوقه بنفس المكان.",
            AutoSize = true, ForeColor = Muted, MaximumSize = new Size(360, 0), Margin = new Padding(0, 0, 0, 12),
        });

        root.Controls.Add(MakeButton("ترجمة الشاشة كاملة", "Ctrl+Alt+T", () => TranslateFullScreen(false)));
        root.Controls.Add(MakeButton("تحديد منطقة وترجمتها", "Ctrl+Alt+R", SelectRegion));
        root.Controls.Add(btnLast = MakeButton("ترجمة آخر منطقة محددة", "Ctrl+Alt+A", TranslateLastRegion));
        root.Controls.Add(MakeButton("إخفاء الترجمة", "Esc", ClearAll));
        btnLast.Enabled = settings.LastRegion != null;

        live = new CheckBox
        {
            Text = "ترجمة مباشرة (تتحدث لحالها)",
            AutoSize = true, ForeColor = Fg, Checked = settings.Continuous,
            Margin = new Padding(0, 10, 0, 0),
        };
        continuous = live.Checked;
        live.CheckedChanged += (_, _) => OnContinuousChanged();
        root.Controls.Add(live);
        root.Controls.Add(new Label
        {
            Text = "كل ما تغيّر النص بالشاشة تتحدث الترجمة. بدونها تترجم مرة وحدة.", AutoSize = true, ForeColor = Muted,
            MaximumSize = new Size(360, 0),
            Margin = new Padding(0, 0, 0, 6),
        });

        root.Controls.Add(new Label
        {
            Text = "الترجمة بـ:   (Ctrl+Alt+E للتبديل)", AutoSize = true, ForeColor = Fg, Margin = new Padding(0, 8, 0, 2),
        });
        var pick = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft, AutoSize = true, WrapContents = false, Margin = new Padding(0),
        };
        engineButtons = Enum.GetValues<EngineChoice>().Select(ch =>
        {
            var rb = new RadioButton
            {
                Text = TranslationService.Label(ch), AutoSize = true, ForeColor = Fg, Tag = ch,
                Checked = ch == translator.Choice, Margin = new Padding(0, 0, 14, 0),
            };
            rb.CheckedChanged += (_, _) => { if (rb.Checked) SetEngine(ch); };
            pick.Controls.Add(rb);
            return rb;
        }).ToArray();
        root.Controls.Add(pick);
        root.Controls.Add(new Label
        {
            Text = "المحلي فوري وبدون إنترنت. ترجمة Google أدق، وترجمة Claude Code الأدق بس أبطأ (~٣ ث).",
            AutoSize = true, ForeColor = Muted, MaximumSize = new Size(360, 0), Margin = new Padding(0, 2, 0, 4),
        });

        status = new Label
        {
            AutoSize = true, MaximumSize = new Size(360, 0), ForeColor = Muted, Margin = new Padding(0, 6, 0, 8),
            Text = "جاهز.",
        };
        root.Controls.Add(status);

        root.Controls.Add(new Label
        {
            Text = "حالة الخدمات:", AutoSize = true, ForeColor = Fg, Margin = new Padding(0, 2, 0, 0),
        });
        engine = new Label
        {
            AutoSize = true, MaximumSize = new Size(360, 0), ForeColor = Muted, Margin = new Padding(0, 0, 0, 6),
        };
        root.Controls.Add(engine);

        root.Controls.Add(new Label
        {
            AutoSize = true, ForeColor = Muted, MaximumSize = new Size(360, 0),
            Text = "إيقاف أو تشغيل الترجمة:  Ctrl+Alt+L\nتبديل خدمة الترجمة:  Ctrl+Alt+E\nفتح أو إخفاء هذي اللوحة:  Ctrl+Alt+O\nإغلاق البرنامج:  Ctrl+Alt+Q\nإذا سكّرت اللوحة، يكمل البرنامج شغّال جنب الساعة.",
        });

        var menu = new ContextMenuStrip { RightToLeft = RightToLeft.Yes };
        menu.Items.Add("فتح اللوحة", null, (_, _) => ShowPanel());
        menu.Items.Add("ترجمة الشاشة كاملة", null, (_, _) => TranslateFullScreen(false));
        menu.Items.Add("تحديد منطقة وترجمتها", null, (_, _) => SelectRegion());
        var engMenu = new ToolStripMenuItem("الترجمة بـ");
        engineMenu = Enum.GetValues<EngineChoice>().Select(ch =>
        {
            var it = new ToolStripMenuItem(TranslationService.Label(ch)) { Checked = ch == translator.Choice };
            it.Click += (_, _) => SetEngine(ch);
            engMenu.DropDownItems.Add(it);
            return it;
        }).ToArray();
        menu.Items.Add(engMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("إغلاق البرنامج", null, (_, _) => Quit());
        tray = new NotifyIcon { Icon = Icon, Text = "مترجم الشاشة", Visible = true, ContextMenuStrip = menu };
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowPanel(); };

        try { ocr = new OcrService(); }
        catch (Exception ex) { SetStatus(ex.Message); }
        EnginesReady = StartEngines();
    }

    // للفحص الذاتي (--latency)
    public event Action<IReadOnlyList<(TextBlock block, string text)>>? Rendered;
    public Task EnginesReady { get; }
    public TranslationService Translator => translator;
    public void StartLive(Rectangle r)
    {
        live.Checked = true;
        Start(r, false);
    }

    async Task StartEngines()
    {
        // المترجم المحلي (فوري): ينزل أول مرة ويتحمّل بالخلفية
        var local = translator.Local.EnsureLoadedAsync(() =>
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(ShowEngines);
        });
        await RefreshEngine();
        // جلسة Claude Code تنفتح من الحين، عشان أول جملة ما تنتظر تشغيلها (~٣ ثواني)
        if (translator.Claude.State == "جاهز") await Task.Run(translator.Claude.WarmUpAsync);
        await local;
        if (!IsDisposed) ShowEngines();
    }

    void ShowEngines() => engine.Text = string.Join("\n", translator.Engines.Select(e =>
        $"• {e.Name}: {e.State}{(e.Ready ? " ✓" : "")}"));

    async Task RefreshEngine()
    {
        ShowEngines();
        await translator.Claude.StatusAsync();
        if (!IsDisposed) ShowEngines();
    }

    Button MakeButton(string text, string keys, Action onClick)
    {
        var b = new Button
        {
            Text = $"{text}      {keys}", Width = 360, Height = 42, FlatStyle = FlatStyle.Flat, BackColor = Card,
            ForeColor = Fg, TextAlign = ContentAlignment.MiddleRight, Margin = new Padding(0, 0, 0, 8),
            Cursor = Cursors.Hand, Padding = new Padding(8, 0, 8, 0),
        };
        b.FlatAppearance.BorderColor = Color.FromArgb(38, 43, 58);
        b.Click += (_, _) => onClick();
        return b;
    }

    static Icon MakeIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var bg = new SolidBrush(Color.FromArgb(37, 99, 235));
            g.FillEllipse(bg, 0, 0, 31, 31);
            using var f = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel);
            var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("ع", f, Brushes.White, new RectangleF(0, -1, 32, 32), fmt);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    // ---------------- أول تشغيل: اختيار وش يترجم ----------------
    protected override void SetVisibleCore(bool value)
    {
        if (firstShow && askOnStart)
        {
            // اللوحة ما تظهر أول مرة: بدالها نافذة الاختيار
            firstShow = false;
            CreateHandle();
            BeginInvoke(AskStart);
            value = false;
        }
        firstShow = false;
        base.SetVisibleCore(value);
    }

    void AskStart()
    {
        using var f = new StartChoiceForm(settings.LastRegion != null) { Icon = Icon };
        var choice = f.ShowDialog() == DialogResult.OK ? f.Choice : StartChoice.None;
        if (choice == StartChoice.None) { ShowPanel(); return; }

        live.Checked = true;      // الترجمة المباشرة: تتحدث مع أي نص يتغير
        tray.ShowBalloonTip(3500, "الترجمة المباشرة شغّالة",
            "إيقاف أو تشغيل: Ctrl+Alt+L  •  اللوحة: Ctrl+Alt+O", ToolTipIcon.Info);
        trayHintShown = true;
        switch (choice)
        {
            case StartChoice.Full: TranslateFullScreen(false); break;
            case StartChoice.Region:
                SelectRegion();
                if (cts == null) ShowPanel();      // ألغى التحديد
                break;
            case StartChoice.Last: TranslateLastRegion(); break;
        }
    }

    // ---------------- النافذة والاختصارات ----------------
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // اللوحة نفسها ما تنقرأ لو كانت فوق النص
        Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
        const uint CA = Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT;
        var failed = new List<string>();
        void Reg(int id, Keys k, string name)
        {
            if (!Native.RegisterHotKey(Handle, id, CA, (uint)k)) failed.Add(name);
        }
        Reg(HK_FULL, Keys.T, "Ctrl+Alt+T");
        Reg(HK_REGION, Keys.R, "Ctrl+Alt+R");
        Reg(HK_LAST, Keys.A, "Ctrl+Alt+A");
        Reg(HK_LIVE, Keys.L, "Ctrl+Alt+L");
        Reg(HK_PANEL, Keys.O, "Ctrl+Alt+O");
        Reg(HK_QUIT, Keys.Q, "Ctrl+Alt+Q");
        Reg(HK_ENGINE, Keys.E, "Ctrl+Alt+E");
        if (failed.Count > 0)
            SetStatus("هذي الاختصارات مستخدمة في برنامج ثاني: " + string.Join("، ", failed));
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_HOTKEY)
        {
            switch ((int)m.WParam)
            {
                case HK_FULL: TranslateFullScreen(true); break;
                case HK_REGION: SelectRegion(); break;
                case HK_LAST: TranslateLastRegion(); break;
                case HK_LIVE: ToggleRunning(); break;
                case HK_PANEL: if (Visible) Hide(); else ShowPanel(); break;
                case HK_QUIT: Quit(); break;
                case HK_ESC: ClearAll(); break;
                case HK_ENGINE: SetEngine((EngineChoice)(((int)translator.Choice + 1) % 3)); break;
            }
            return;
        }
        base.WndProc(ref m);
    }

    void SetEsc(bool on)
    {
        if (on == escRegistered) return;
        if (on) escRegistered = Native.RegisterHotKey(Handle, HK_ESC, Native.MOD_NOREPEAT, (uint)Keys.Escape);
        else
        {
            Native.UnregisterHotKey(Handle, HK_ESC);
            escRegistered = false;
        }
    }

    void ShowPanel()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        _ = RefreshEngine();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!trayHintShown)
            {
                trayHintShown = true;
                tray.ShowBalloonTip(3000, "مترجم الشاشة", "البرنامج شغّال هنا. Ctrl+Alt+T للترجمة، Ctrl+Alt+O للوحة.", ToolTipIcon.Info);
            }
            return;
        }
        base.OnFormClosing(e);
    }

    public void Quit()
    {
        exiting = true;
        cts?.Cancel();
        translator.Claude.Shutdown();
        tray.Visible = false;
        tray.Dispose();
        Application.Exit();
    }

    void SetStatus(string text)
    {
        if (InvokeRequired) { BeginInvoke(() => SetStatus(text)); return; }
        status.Text = text;
    }

    // ---------------- الأوامر ----------------
    void TranslateFullScreen(bool toggle)
    {
        if (toggle && overlay.Visible && areaIsFull) { ClearAll(); return; }
        Start(Screen.FromPoint(Cursor.Position).Bounds, true);
    }

    void SelectRegion()
    {
        Stop();
        overlay.Hide();
        using var sel = new RegionSelector();
        if (sel.ShowDialog() == DialogResult.OK && sel.Result is { } r)
        {
            settings.LastRegion = r;
            settings.Save();
            btnLast.Enabled = true;
            Start(r, false);
        }
    }

    void TranslateLastRegion()
    {
        if (settings.LastRegion is { } r) Start(r, false);
        else SelectRegion();
    }

    /// <summary>تبديل المحرك: يحفظه، ويعيد ترجمة اللي على الشاشة فيه على طول.</summary>
    void SetEngine(EngineChoice ch)
    {
        if (translator.Choice == ch) return;
        translator.Choice = ch;
        settings.Engine = ch;
        settings.Save();
        foreach (var rb in engineButtons) rb.Checked = (EngineChoice)rb.Tag! == ch;
        for (int i = 0; i < engineMenu.Length; i++) engineMenu[i].Checked = (EngineChoice)i == ch;
        var label = TranslationService.Label(ch);
        SetStatus("الترجمة الحين بـ " + label + ".");
        if (!Visible) tray.ShowBalloonTip(1500, "مترجم الشاشة", "الترجمة الحين بـ " + label, ToolTipIcon.Info);
        if (cts != null) Start(area, areaIsFull);
    }

    void OnContinuousChanged()
    {
        continuous = live.Checked;
        settings.Continuous = continuous;
        settings.Save();
        if (continuous && overlay.Visible && cts == null) Start(area, areaIsFull);
        SetStatus(continuous ? "الترجمة المستمرة شغّالة." : "الترجمة المستمرة متوقفة.");
    }

    /// <summary>Ctrl+Alt+L: إيقاف الترجمة وإخفاؤها، أو تشغيلها من جديد على آخر مكان.</summary>
    void ToggleRunning()
    {
        if (cts != null || overlay.Visible) { ClearAll(); return; }
        if (!live.Checked) live.Checked = true;
        if (area.IsEmpty) TranslateFullScreen(false);
        else Start(area, areaIsFull);
    }

    void ClearAll()
    {
        Stop();
        overlay.Clear();
        SetEsc(false);
        SetStatus("تم إخفاء الترجمة.");
    }

    void Stop()
    {
        cts?.Cancel();
        cts = null;
    }

    void Start(Rectangle target, bool full)
    {
        if (ocr == null) { ShowPanel(); return; }
        Stop();
        area = target;
        areaIsFull = full;
        var c = cts = new CancellationTokenSource();
        SetStatus("أقرأ الشاشة…");
        _ = Task.Run(() => Loop(target, c));
    }

    void Render(CancellationTokenSource c, Rectangle target, List<(TextBlock block, string text)> items)
    {
        if (IsDisposed) return;
        BeginInvoke(() =>
        {
            if (cts != c) return;
            overlay.ShowBlocks(target, items);
            Rendered?.Invoke(items);
            // بالترجمة المباشرة ما نحجز Esc عشان ما نخرب قوائم الألعاب
            SetEsc(!continuous);
        });
    }

    void Report(int count, int missing, TimeSpan took)
    {
        var msg = count == 0
            ? "ما لقيت نص إنجليزي هنا."
            : $"تمت ترجمة {count - missing} من {count} نص ({took.TotalSeconds:0.00} ث).";
        if (translator.Note.Length > 0) msg += " " + translator.Note;
        SetStatus(msg);
    }

    async Task Loop(Rectangle target, CancellationTokenSource c)
    {
        try
        {
            if (continuous) await LiveLoop(target, c);
            if (!continuous) await Once(target, c);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SetStatus("خطأ: " + ex.Message);
        }
        finally
        {
            if (IsHandleCreated && !IsDisposed)
                BeginInvoke(() => { if (cts == c) cts = null; });
        }
    }

    /// <summary>ترجمة مرة وحدة.</summary>
    async Task Once(Rectangle target, CancellationTokenSource c)
    {
        for (int retries = 0; ; retries++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var shot = ScreenCapture.Grab(target);
            var blocks = TextGrouping.Group(await ocr!.ReadAsync(shot, target.Location));
            var tr = await translator.TranslateAsync(blocks.Select(b => b.Text).ToList(), c.Token);
            Render(c, target, blocks.Zip(tr).Where(x => !string.IsNullOrWhiteSpace(x.Second)).Select(x => (x.First, x.Second!)).ToList());
            Report(blocks.Count, tr.Count(string.IsNullOrWhiteSpace), sw.Elapsed);
            if (!tr.Any(string.IsNullOrWhiteSpace) || retries >= 4) return;
            await Task.Delay(1500, c.Token);
        }
    }

    /// <summary>الترجمة المباشرة: لقطة كل ~٥٠ms، وقراءة الجزء المتغير، وكل نص يظهر أول ما تجهز ترجمته.</summary>
    async Task LiveLoop(Rectangle target, CancellationTokenSource c)
    {
        var token = c.Token;
        const int interval = 50;
        using var reader = new LiveReader(ocr!, target);
        var tracker = new TextTracker();          // نقفل عليه: الترجمات توصل من خيوط ثانية
        var shown = new List<(TextBlock block, string text)>();

        // يُستدعى داخل القفل
        void Refresh()
        {
            var now = tracker.Visible(DateTime.UtcNow);
            if (token.IsCancellationRequested || now.SequenceEqual(shown)) return;
            shown = now;
            Render(c, target, now);
        }

        async Task Translate(List<Track> batch, List<string> texts, CancellationTokenSource work)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var tr = new string?[texts.Count];
            try { tr = await translator.TranslateAsync(texts, work.Token); }
            catch (OperationCanceledException) { }
            catch { /* نعيد المحاولة بعد شوي */ }
            lock (tracker)
            {
                for (int i = 0; i < batch.Count; i++)
                {
                    if (batch[i].Work != work) continue;       // النص اختفى أو لسا ينكتب
                    batch[i].Work = null;
                    if (!work.IsCancellationRequested) tracker.Done(batch[i], texts[i], tr[i], DateTime.UtcNow);
                }
                work.Dispose();
                Refresh();
                if (!token.IsCancellationRequested)
                    Report(tracker.Tracks.Count, tracker.Tracks.Count(t => t.Shown == null), sw.Elapsed);
            }
        }

        void Launch(List<Track> batch)
        {
            var work = CancellationTokenSource.CreateLinkedTokenSource(token);
            var texts = batch.Select(t => t.Text).ToList();
            foreach (var t in batch) t.Work = work;
            _ = Task.Run(() => Translate(batch, texts, work));
        }

        try
        {
            while (continuous)
            {
                token.ThrowIfCancellationRequested();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var dirty = reader.Capture();
                bool reread;
                lock (tracker)
                {
                    tracker.Confirm(dirty);
                    reread = tracker.NeedsReread;
                }
                long captured = sw.ElapsedMilliseconds;
                if (!dirty.IsEmpty || reread || reader.FullDue)
                {
                    var blocks = await reader.ReadAsync(reread ? Rectangle.Empty : dirty);
                    lock (tracker) tracker.Update(blocks, DateTime.UtcNow);
                }
                lock (tracker)
                {
                    // المحلي مجاني وسريع فنبدأ على طول. Google وClaude ننتظر تأكيد القراءة عشان ما نكثر الطلبات.
                    // اللي مترجم من قبل ياخذ ترجمته من الذاكرة على طول
                    bool eager = translator.Choice == EngineChoice.Local && translator.Local.Ready;
                    var todo = new List<Track>();
                    foreach (var t in tracker.Pending(DateTime.UtcNow))
                    {
                        var one = new[] { t.Text };
                        if (translator.Cached(one)[0] is { } v)
                        {
                            if (translator.AllDone(one)) { tracker.Done(t, t.Text, v, DateTime.UtcNow); continue; }
                            if (t.Shown == null) TextTracker.Show(t, v, "", t.Text);      // من خدمة ثانية، لين يرد المختار
                        }
                        if (eager || t.Confirmed) todo.Add(t);
                    }
                    // المحلي: كل نص لحاله ويظهر أول ما يجهز. Google وClaude: طلب واحد للكل
                    if (eager) foreach (var t in todo) Launch(new List<Track> { t });
                    else if (todo.Count > 0) Launch(todo);
                    Refresh();
                }
                // لو الشاشة تتغير باستمرار (فيديو) نرتاح نص وقت القراءة عشان ما نشغل المعالج كامل
                long ocrMs = sw.ElapsedMilliseconds - captured;
                await Task.Delay((int)Math.Max(Math.Max(5, interval - sw.ElapsedMilliseconds), ocrMs / 2), token);
            }
        }
        finally
        {
            lock (tracker) tracker.Clear();
        }
    }
}
