namespace ArabicScreenTranslator;

/// <summary>نص واحد على الشاشة، من أول ما يظهر لين يختفي.</summary>
sealed class Track
{
    public string Text = "", Key = "";
    public RectangleF Box;                 // مكانه الحين
    public float LineHeight;

    public string? Shown;                  // ترجمته الظاهرة
    public string ShownKey = "", ShownText = "";   // الكلام اللي ترجمته ظاهرة
    public RectangleF ShownBox;
    public float ShownLineHeight;

    public bool Confirmed;                 // انقرأ مرتين بدون تغيير (مو نص لسا يظهر)
    public bool Growing;                   // ينكتب حرف حرف
    public DateTime Born, ChangedAt, RetryAt;
    public int Missed, Fails;
    public int Reads = 1;                  // كم مرة انقرأ بنفس الكلام
    public string AltKey = "", AltText = "";       // قراءة مختلفة شوي، تنتظر تأكيد
    public int AltReads;                   // كم قراءة ورا بعض ما طلع فيها الكلام الأول
    public CancellationTokenSource? Work;  // ترجمته الشغّالة
}

/// <summary>
/// يتابع كل نص لحاله بين القراءات:
/// - غلطة قراءة بحرف ما تلغي الترجمة ولا تعيدها.
/// - النص اللي يتحرك تتحرك ترجمته معه، واللي يتبدل تختفي ترجمته القديمة على طول.
/// - النص اللي ينكتب حرف حرف ننتظره يوقف.
/// مو آمن لعدة خيوط: اللي يستخدمه يقفل عليه.
/// </summary>
sealed class TextTracker
{
    /// <summary>كم نستنى بعد آخر حرف قبل ما نترجم نص ينكتب.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(250);

    /// <summary>جملة بدون نقطة بآخرها ممكن تكون بداية نص ينكتب: ما نعرضها إلا إذا ثبتت هالمدة.</summary>
    static readonly TimeSpan Steady = TimeSpan.FromMilliseconds(100);

    /// <summary>نص ما كمّل هالمدة وبعدها طال = ترجمته كانت لجزء ناقص، فنشيلها.</summary>
    static readonly TimeSpan Fragment = TimeSpan.FromMilliseconds(400);

    readonly List<Track> tracks = new();
    public IReadOnlyList<Track> Tracks => tracks;

    /// <summary>فيه نص ما انقرأ آخر مرة: لازم نعيد القراءة عشان نتأكد إنه اختفى فعلًا.</summary>
    public bool NeedsReread => tracks.Any(t => t.Missed > 0);

    /// <summary>قراءة جديدة للمنطقة كاملة.</summary>
    public void Update(IReadOnlyList<TextBlock> blocks, DateTime now)
    {
        var keys = blocks.Select(b => TextMatch.Norm(b.Text)).ToArray();
        var free = new List<Track>(tracks);
        var owner = new Track?[blocks.Count];
        var partial = new bool[blocks.Count];

        // ١) نفس الكلام بالضبط (الأقرب مكانًا، لأن الكلمة ممكن تتكرر)
        Claim((t, i) => t.Key == keys[i], (t, i) => Accept(t, blocks[i], keys[i], now));
        // ٢) ينكتب من قبل وزاد عليه حرف
        Claim((t, i) => t.Growing && SameStart(t, blocks[i]) && Grew(t.Key, keys[i]), (t, i) => Grow(t, blocks[i], keys[i], now));
        // ٣) نفس المكان وكلام شبه مطابق
        Claim((t, i) => Near(t, blocks[i]) && TextMatch.Similar(t.Key, keys[i]), (t, i) => Accept(t, blocks[i], keys[i], now));
        // ٤) بدا ينكتب: بدايته نفسها وطال
        Claim((t, i) => SameStart(t, blocks[i]) && Grew(t.Key, keys[i]), (t, i) => Grow(t, blocks[i], keys[i], now));
        // ٥) انقرأ جزء منه بس: غالبًا OCR فاته سطر، فنعطيه فرصة قراءة ثانية
        Claim((t, i) => t.Missed == 0 && !t.Growing && Overlap(t.Box, blocks[i].Box) > 0.2f && Part(t.Key, keys[i]),
              (t, i) => { t.Missed++; partial[i] = true; });

        for (int i = 0; i < blocks.Count; i++)
        {
            if (owner[i] != null) continue;
            tracks.Add(new Track
            {
                Text = blocks[i].Text, Key = keys[i], Box = blocks[i].Box, LineHeight = blocks[i].LineHeight,
                Born = now, ChangedAt = now,
            });
        }

        // اللي ما انقرأ: إذا جاء نص ثاني بمكانه يروح فورًا، وإلا نتأكد بقراءة ثانية
        foreach (var t in free)
            if (++t.Missed >= 2 || blocks.Where((_, i) => !partial[i]).Any(b => Overlap(t.Box, b.Box) > 0.3f))
                Remove(t);

        void Claim(Func<Track, int, bool> match, Action<Track, int> apply)
        {
            for (int i = 0; i < blocks.Count; i++)
            {
                if (owner[i] != null) continue;
                var best = free.Where(t => match(t, i)).MinBy(t => Distance(t.Box, blocks[i].Box));
                if (best == null) continue;
                owner[i] = best;
                free.Remove(best);
                apply(best, i);
            }
        }
    }

    /// <summary>الشاشة ما تغيّرت بمكان النص (dirty = الجزء اللي تغيّر) يعني قراءته مؤكدة.</summary>
    public void Confirm(Rectangle dirty)
    {
        foreach (var t in tracks)
        {
            // التغيير اللي جنب النص ممكن يكون بقيته تنكتب
            if (t.Missed > 0 || RectangleF.Inflate(t.Box, t.LineHeight * 2, t.LineHeight).IntersectsWith(dirty)) continue;
            t.Confirmed = true;
            // الصورة ثبتت على القراءة الجديدة، يعني الكلام تغيّر فعلًا
            if (t.AltKey != "" && AltNeeds(t) < int.MaxValue) SetText(t, t.AltText, t.AltKey, DateTime.UtcNow);
        }
    }

    /// <summary>النصوص اللي لازم تنترجم الحين.</summary>
    public List<Track> Pending(DateTime now) => tracks.Where(t =>
        t.Work == null && t.Missed == 0 && t.ShownKey != t.Key && now >= t.RetryAt &&
        (!t.Growing || now - t.ChangedAt >= Settle)).ToList();

    public void Done(Track t, string text, string? translation, DateTime now)
    {
        var key = TextMatch.Norm(text);
        if (string.IsNullOrWhiteSpace(translation))
        {
            t.RetryAt = now.AddSeconds(Math.Min(30, 2 << Math.Min(t.Fails++, 4)));
            return;
        }
        t.Fails = 0;
        Show(t, translation, key, text);
        if (t.Key == key) t.Growing = false;
    }

    public static void Show(Track t, string translation, string key, string text)
    {
        t.ShownText = text;
        t.Shown = translation;
        t.ShownKey = key;
        t.ShownBox = t.Box;
        t.ShownLineHeight = t.LineHeight;
    }

    /// <summary>الترجمات الظاهرة الحين. الجملة المكتملة تظهر بدون انتظار التأكيد.</summary>
    public List<(TextBlock block, string text)> Visible(DateTime now) => tracks
        .Where(t => t.Shown != null && (t.Confirmed && now - t.Born >= Steady || ".!?".Contains(t.ShownText[^1])))
        .Select(t => (new TextBlock(t.ShownText, t.ShownBox, t.ShownLineHeight), t.Shown!)).ToList();

    public void Clear()
    {
        foreach (var t in tracks.ToList()) Remove(t);
    }

    void Remove(Track t)
    {
        tracks.Remove(t);
        Abandon(t);
    }

    /// <summary>ما عاد نحتاج ترجمته الشغّالة. الطلب ينلغي إذا ما فيه نص ثاني ينتظره.</summary>
    void Abandon(Track t)
    {
        var work = t.Work;
        t.Work = null;
        if (work != null && tracks.All(o => o.Work != work)) work.Cancel();
    }

    static void Accept(Track t, TextBlock b, string key, DateTime now)
    {
        t.Missed = 0;
        t.Confirmed = true;
        if (t.Key == key)
        {
            t.Reads++;
            t.AltKey = "";
        }
        else
        {
            // قراءة مختلفة: يا إن الكلام تغيّر، أو الخلفية المتحركة خربت القراءة. ما نبدّل إلا إذا الكلام الأول ما رجع ينقرأ.
            // لين نبدّل وتوصل ترجمتها، الترجمة الحالية تبقى
            t.AltReads = t.AltKey != "" ? t.AltReads + 1 : 1;
            t.AltKey = key;
            t.AltText = b.Text;
            if (t.AltReads >= AltNeeds(t)) SetText(t, b.Text, key, now);
        }

        // فرق بسيط بالمكان = اهتزاز بالقراءة، ما نحرك الصندوق عشانه
        float tol = Math.Max(3, t.LineHeight * 0.25f);
        if (Math.Abs(t.Box.X - b.Box.X) > tol || Math.Abs(t.Box.Y - b.Box.Y) > tol ||
            Math.Abs(t.Box.Right - b.Box.Right) > tol || Math.Abs(t.Box.Bottom - b.Box.Bottom) > tol)
        {
            t.Box = b.Box;
            t.LineHeight = b.LineHeight;
            if (t.ShownKey == t.Key) { t.ShownBox = t.Box; t.ShownLineHeight = t.LineHeight; }
        }
    }

    /// <summary>كم قراءة مختلفة ورا بعض نحتاج عشان نعتمدها.</summary>
    static int AltNeeds(Track t)
    {
        int worse = TextMatch.Unknown(t.AltKey) - TextMatch.Unknown(t.Key);
        if (TextMatch.Same(t.Key, t.AltKey)) return worse < 0 ? 2 : int.MaxValue;     // نفس الكلام: بس إذا أنظف
        if (worse > 0) return 4;
        return worse < 0 || t.Reads < 3 ? 2 : t.Reads < 8 ? 3 : 4;
    }

    void Grow(Track t, TextBlock b, string key, DateTime now)
    {
        // اللي نترجمه صار ناقص. لو فيه ترجمة ظاهرة للجزء الأول تبقى بمكانها لين يكتمل
        Abandon(t);
        t.Missed = 0;
        t.Growing = true;
        if (t.Shown == null || !t.Confirmed || now - t.Born < Fragment)
        {
            t.Shown = null;
            t.ShownKey = "";
            t.Confirmed = false;
            t.Born = now;
        }
        t.Box = b.Box;
        t.LineHeight = b.LineHeight;
        SetText(t, b.Text, key, now);
    }

    static void SetText(Track t, string text, string key, DateTime now)
    {
        t.Text = text;
        t.Key = key;
        t.AltKey = "";
        t.Reads = 1;
        t.ChangedAt = now;
        t.RetryAt = DateTime.MinValue;
        t.Fails = 0;
    }

    static bool Near(Track t, TextBlock b) => Overlap(t.Box, b.Box) > 0.3f || Distance(t.Box, b.Box) < t.LineHeight * 3;

    static bool SameStart(Track t, TextBlock b) =>
        Math.Abs(t.Box.X - b.Box.X) < t.LineHeight && Math.Abs(t.Box.Y - b.Box.Y) < t.LineHeight * 0.6f;

    /// <summary>آخر كلمة ممكن تكون ناقصة أو مقروءة غلط، فنقارن اللي قبلها.</summary>
    static bool Grew(string old, string now)
    {
        if (now.Length <= old.Length) return false;
        if (now.StartsWith(old)) return true;
        int cut = old.LastIndexOf(' ');
        if (cut <= 0 || !TextMatch.Similar(old[..cut], now[..cut])) return false;
        var word = old[(cut + 1)..];
        return word == "?" || now[(cut + 1)..].StartsWith(word[..Math.Max(1, word.Length - 1)]);
    }

    static bool Part(string whole, string part) =>
        part.Length < whole.Length && part.Length > 0 && (whole.StartsWith(part) || whole.EndsWith(part));

    /// <summary>نسبة التداخل من الأصغر فيهم.</summary>
    static float Overlap(RectangleF a, RectangleF b)
    {
        var r = RectangleF.Intersect(a, b);
        return r.Width * r.Height / Math.Max(1, Math.Min(a.Width * a.Height, b.Width * b.Height));
    }

    static float Distance(RectangleF a, RectangleF b) =>
        Math.Abs(a.X + a.Width / 2 - b.X - b.Width / 2) + Math.Abs(a.Y + a.Height / 2 - b.Y - b.Height / 2);
}
