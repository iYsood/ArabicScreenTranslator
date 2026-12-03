using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace ArabicScreenTranslator;

/// <summary>محرك ترجمة: يرجع ترجمة لكل نص (أو null للي فشل)، أو null كامل إذا ما رد.</summary>
interface IEngine
{
    string Name { get; }
    /// <summary>متاح ومو في فترة راحة بعد رفض.</summary>
    bool Ready { get; }
    /// <summary>وصف حالته للوحة التحكم.</summary>
    string State { get; }
    Task<string?[]?> TranslateAsync(IReadOnlyList<string> texts, CancellationToken ct);
}

static class Net
{
    public static readonly HttpClient Http = Create();

    static HttpClient Create()
    {
        var c = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.All,
        })
        { Timeout = TimeSpan.FromSeconds(8) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
        return c;
    }

    public static IEnumerable<List<string>> Chunks(IReadOnlyList<string> texts, int maxItems, int maxChars)
    {
        var cur = new List<string>();
        int size = 0;
        foreach (var t in texts)
        {
            if (cur.Count > 0 && (cur.Count >= maxItems || size + t.Length > maxChars))
            {
                yield return cur;
                cur = new List<string>();
                size = 0;
            }
            cur.Add(t);
            size += t.Length;
        }
        if (cur.Count > 0) yield return cur;
    }
}

/// <summary>
/// الترجمة على مرحلتين:
/// ١. فورية: المترجم المحلي (~٠٫٣ ثانية، بدون إنترنت) — تنعرض على طول.
/// ٢. دقيقة: Google المجاني، وإذا فشل Claude Code — تستبدل المحلية لما توصل.
/// كل ترجمة تنحفظ، فما ينرسل نفس النص مرتين.
/// </summary>
sealed class TranslationService
{
    readonly TranslationCache cache = new();        // الترجمات الدقيقة
    readonly TranslationCache quick = new();        // ترجمات المترجم المحلي
    public ClaudeCodeTranslator Claude { get; } = new();
    public LocalTranslator Local { get; } = new();
    readonly IEngine[] accurate;
    /// <summary>كل المحركات بالترتيب (للوحة).</summary>
    public IReadOnlyList<IEngine> Engines { get; }

    /// <summary>وصف قصير لآخر ترجمة (يظهر في اللوحة).</summary>
    public string Note { get; private set; } = "";

    /// <summary>كم أخذ كل محرك بآخر ترجمة (للفحص).</summary>
    public string LastTiming { get; private set; } = "";

    public TranslationService()
    {
        accurate = new IEngine[] { new GoogleFreeEngine(), Claude };
        Engines = new IEngine[] { Local, accurate[0], Claude };
    }

    string? Best(string t) => cache.Get(t) ?? quick.Get(t);

    /// <summary>أفضل ترجمة محفوظة (دقيقة، وإلا المحلية). فوري، بدون شبكة.</summary>
    public string?[] Cached(IReadOnlyList<string> texts) => texts.Select(Best).ToArray();

    /// <summary>هل كل النصوص لها ترجمة دقيقة؟ (وإلا نطلبها من Google/Claude)</summary>
    public bool AllAccurate(IReadOnlyList<string> texts) => texts.All(t => cache.ContainsKey(t));

    /// <summary>المرحلة الفورية: المترجم المحلي للي ما له ترجمة أبد.</summary>
    public async Task<string?[]> FastAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        var todo = texts.Distinct().Where(t => Best(t) == null).ToList();
        if (todo.Count > 0 && Local.Ready)
        {
            var r = await Local.TranslateAsync(todo, ct);
            if (r != null)
                for (int i = 0; i < todo.Count; i++)
                    if (!string.IsNullOrWhiteSpace(r[i])) quick[todo[i]] = r[i];
        }
        return Cached(texts);
    }

    /// <summary>المرحلة الدقيقة: Google ثم Claude. يرجع الدقيقة، وإلا المحلية.</summary>
    public async Task<string?[]> TranslateAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        var todo = texts.Distinct().Where(t => !cache.ContainsKey(t)).ToList();
        var used = new List<string>();
        var timing = new List<string>();
        Note = "";

        foreach (var engine in accurate)
        {
            var missing = todo.Where(t => !cache.ContainsKey(t)).ToList();
            if (missing.Count == 0) break;
            if (!engine.Ready) continue;
            string?[]? r = null;
            var t0 = System.Diagnostics.Stopwatch.StartNew();
            try { r = await engine.TranslateAsync(missing, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* نكمل على اللي بعده */ }
            finally { timing.Add($"{engine.Name} {t0.ElapsedMilliseconds}ms"); }
            if (r == null) continue;
            int got = 0;
            for (int i = 0; i < missing.Count && i < r.Length; i++)
                if (!string.IsNullOrWhiteSpace(r[i])) { cache[missing[i]] = r[i]!.Trim(); got++; }
            if (got > 0 && engine is not GoogleFreeEngine) used.Add(engine.Name);
        }

        LastTiming = string.Join(", ", timing);
        int left = todo.Count(t => !cache.ContainsKey(t));
        if (used.Count > 0) Note = "Google ما رد، فحسّنتها عبر " + string.Join(" و", used) + ".";
        if (left > 0)
            Note += Local.Ready
                ? $" {left} نص بترجمة المترجم المحلي بس (Google وClaude ما ردوا)."
                : Claude.Installed
                    ? $" ما قدرت أترجم {left} نص: Google حاظر مؤقتًا وClaude Code ما رد."
                    : $" ما قدرت أترجم {left} نص: Google حاظر مؤقتًا.";
        return Cached(texts);
    }
}

/// <summary>
/// ذاكرة الترجمات: نفس الجملة لو انقرأت بفرق بسيط (OCR غلط بحرف، نقطة زايدة، فيديو ورا النص)
/// تاخذ نفس الترجمة فورًا بدل طلب جديد. هذا يسرّع ويقلل الطلبات اللي تسبب حظر Google.
/// </summary>
sealed class TranslationCache
{
    readonly ConcurrentDictionary<string, string> exact = new();
    readonly LinkedList<(string key, string value)> recent = new();   // للمطابقة التقريبية
    readonly object gate = new();
    const int MaxRecent = 300;

    public static string Norm(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var ch in s)
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            else if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
        return sb.ToString().Trim();
    }

    public bool ContainsKey(string text) => Get(text) != null;

    public string? this[string text] { set { if (value != null) Set(text, value); } }

    void Set(string text, string value)
    {
        var k = Norm(text);
        if (k.Length == 0) return;
        if (exact.Count > 5000) exact.Clear();
        exact[k] = value;
        lock (gate)
        {
            recent.AddFirst((k, value));
            if (recent.Count > MaxRecent) recent.RemoveLast();
        }
    }

    public string? Get(string text)
    {
        var k = Norm(text);
        if (k.Length == 0) return null;
        if (exact.TryGetValue(k, out var v)) return v;
        if (k.Length < 8) return null;            // الكلمات القصيرة لازم تطابق بالضبط
        lock (gate)
        {
            foreach (var (rk, rv) in recent)
            {
                if (Math.Abs(rk.Length - k.Length) > k.Length / 8 + 1) continue;
                if (Similar(rk, k))
                {
                    exact[k] = rv;
                    return rv;
                }
            }
        }
        return null;
    }

    /// <summary>تشابه ٩٠٪ أو أكثر (مسافة Levenshtein).</summary>
    static bool Similar(string a, string b)
    {
        int maxEdits = Math.Max(1, Math.Max(a.Length, b.Length) / 10);
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            int rowMin = cur[0];
            for (int j = 1; j <= b.Length; j++)
            {
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                rowMin = Math.Min(rowMin, cur[j]);
            }
            if (rowMin > maxEdits) return false;      // ما فيه أمل: نوقف بدري
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length] <= maxEdits;
    }
}

/// <summary>Google Translate المجاني (بدون مفتاح). ممكن يحظر مؤقتًا مع كثرة الطلبات (429).</summary>
sealed class GoogleFreeEngine : IEngine
{
    readonly SemaphoreSlim gate = new(4);
    DateTime blockedUntil = DateTime.MinValue;
    int backoffMinutes;

    public string Name => "Google";
    public bool Ready => DateTime.UtcNow >= blockedUntil;
    public string State => Ready ? "شغّال" : "حاظر مؤقتًا (كثرة طلبات)";

    public async Task<string?[]?> TranslateAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        var map = new ConcurrentDictionary<string, string>();
        await Task.WhenAll(Net.Chunks(texts, 10, 1800).Select(c => Chunk(c, map, ct)));
        return texts.Select(t => map.TryGetValue(t, out var v) ? v : null).ToArray();
    }

    async Task Chunk(List<string> chunk, ConcurrentDictionary<string, string> map, CancellationToken ct)
    {
        if (chunk.Count > 1)
        {
            var joined = await Call(string.Join("\n", chunk.Select(t => t.Replace('\n', ' '))), ct);
            var parts = joined?.Split('\n').Select(p => p.Trim()).ToArray();
            if (parts != null && parts.Length == chunk.Count && parts.All(p => p.Length > 0))
            {
                for (int i = 0; i < chunk.Count; i++) map[chunk[i]] = parts[i];
                return;
            }
            if (!Ready) return;
        }
        // الدفعة اختلطت أسطرها: كل نص بطلب لحاله
        await Task.WhenAll(chunk.Select(async t =>
        {
            var r = await Call(t, ct);
            if (!string.IsNullOrWhiteSpace(r)) map[t] = r;
        }));
    }

    async Task<string?> Call(string text, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            for (int attempt = 0; attempt < 2 && Ready; attempt++)
            {
                try
                {
                    using var body = new FormUrlEncodedContent(new[] { KeyValuePair.Create("q", text) });
                    using var resp = await Net.Http.PostAsync(
                        "https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl=ar&dt=t", body, ct);
                    if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        // نرتاح منه ونستخدم البديل. كل ما رفض مرة ثانية نطوّل الراحة (٢، ٤، ٨… لين ٣٠ دقيقة)
                        // عشان ما نضيّع وقت المحاولة على كل جملة وهو لسا حاظر
                        backoffMinutes = Math.Min(30, backoffMinutes == 0 ? 2 : backoffMinutes * 2);
                        blockedUntil = DateTime.UtcNow.AddMinutes(backoffMinutes);
                        return null;
                    }
                    if (resp.IsSuccessStatusCode)
                    {
                        backoffMinutes = 0;
                        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                        var sb = new System.Text.StringBuilder();
                        foreach (var seg in doc.RootElement[0].EnumerateArray())
                            if (seg.ValueKind == JsonValueKind.Array && seg[0].ValueKind == JsonValueKind.String)
                                sb.Append(seg[0].GetString());
                        return sb.ToString();
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { /* شبكة أو مهلة: نعيد المحاولة */ }
                await Task.Delay(500, ct);
            }
            return null;
        }
        finally
        {
            gate.Release();
        }
    }
}

