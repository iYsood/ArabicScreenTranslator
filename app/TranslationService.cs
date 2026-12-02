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
/// الترجمة: Google المجاني أولًا، وأي نص ما انترجم (حظر أو شبكة) يروح لـ Claude Code باشتراكك.
/// كل ترجمة تنحفظ، فما ينرسل نفس النص مرتين.
/// </summary>
sealed class TranslationService
{
    readonly ConcurrentDictionary<string, string> cache = new();
    public ClaudeCodeTranslator Claude { get; } = new();
    public IReadOnlyList<IEngine> Engines { get; }

    /// <summary>وصف قصير لآخر ترجمة (يظهر في اللوحة).</summary>
    public string Note { get; private set; } = "";

    public TranslationService()
    {
        Engines = new IEngine[] { new GoogleFreeEngine(), Claude };
    }

    public async Task<string?[]> TranslateAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        if (cache.Count > 4000) cache.Clear();
        var todo = texts.Distinct().Where(t => !cache.ContainsKey(t)).ToList();
        var used = new List<string>();
        Note = "";

        foreach (var engine in Engines)
        {
            var missing = todo.Where(t => !cache.ContainsKey(t)).ToList();
            if (missing.Count == 0) break;
            if (!engine.Ready) continue;
            string?[]? r = null;
            try { r = await engine.TranslateAsync(missing, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* نكمل على اللي بعده */ }
            if (r == null) continue;
            int got = 0;
            for (int i = 0; i < missing.Count && i < r.Length; i++)
                if (!string.IsNullOrWhiteSpace(r[i])) { cache[missing[i]] = r[i]!.Trim(); got++; }
            if (got > 0 && engine is not GoogleFreeEngine) used.Add(engine.Name);
        }

        int left = todo.Count(t => !cache.ContainsKey(t));
        if (used.Count > 0) Note = "Google ما رد، فترجمتها عبر " + string.Join(" و", used) + ".";
        if (left > 0)
            Note += Claude.Installed
                ? $" ما قدرت أترجم {left} نص: Google حاظر مؤقتًا وClaude Code ما رد (تأكد إنك مسجّل دخول)."
                : $" ما قدرت أترجم {left} نص: Google حاظر مؤقتًا. ثبّت Claude Code عشان يكون بديل (شوف README).";
        return texts.Select(t => cache.TryGetValue(t, out var v) ? v : null).ToArray();
    }
}

/// <summary>Google Translate المجاني (بدون مفتاح). ممكن يحظر مؤقتًا مع كثرة الطلبات (429).</summary>
sealed class GoogleFreeEngine : IEngine
{
    readonly SemaphoreSlim gate = new(4);
    DateTime blockedUntil = DateTime.MinValue;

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
                        blockedUntil = DateTime.UtcNow.AddMinutes(2);     // نرتاح منه ونستخدم البدائل
                        return null;
                    }
                    if (resp.IsSuccessStatusCode)
                    {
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

