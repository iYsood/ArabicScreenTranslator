using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;

namespace ArabicScreenTranslator;

/// <summary>
/// مترجم محلي على المعالج: نموذج opus-mt-en-ar (جامعة هلسنكي) بصيغة ONNX مضغوطة.
/// بدون إنترنت وما ينحظر. يحفظ حسابات الكلمات السابقة (KV cache) بدل ما يعيدها مع كل كلمة،
/// ويترجم الجمل بالتوازي.
/// </summary>
sealed class LocalTranslator : IEngine
{
    public static readonly string ModelDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ArabicScreenTranslator", "models", "opus-mt-en-ar");

    /// <summary>ملفات النموذج (المسار داخل المستودع على Hugging Face).</summary>
    public static readonly string[] Files =
    {
        "tokenizer.json", "onnx/encoder_model_quantized.onnx", "onnx/decoder_model_merged_quantized.onnx",
    };

    const int Eos = 0, Unk = 1;
    const float UnkScore = -20f;
    static readonly Regex SentenceSplit = new(@"(?<=[.!?…])\s+(?=\S)", RegexOptions.Compiled);

    InferenceSession? encoder, decoder;
    Dictionary<string, (int id, float score)> pieces = new();
    string[] idToPiece = Array.Empty<string>();
    int maxPieceLen, langToken, pad;
    string[] pastNames = Array.Empty<string>(), decoderInputs = Array.Empty<string>(), decoderOutputs = Array.Empty<string>();
    readonly SemaphoreSlim slots = new(Parallelism);

    /// <summary>كم جملة تنترجم بنفس الوقت.</summary>
    static readonly int Parallelism = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);

    public string Name => "المترجم المحلي";
    public bool Ready { get; private set; }
    public string State { get; private set; } = "غير محمّل";

    public static bool ModelPresent => Files.All(f => File.Exists(Path.Combine(ModelDir, f)));

    const string BaseUrl = "https://huggingface.co/Xenova/opus-mt-en-ar/resolve/main/";

    /// <summary>ينزّل النموذج (~١١٠ ميجا) أول مرة، ويحمّله. يُستدعى بالخلفية.</summary>
    public async Task EnsureLoadedAsync(Action? changed = null)
    {
        try
        {
            if (!ModelPresent)
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
                foreach (var f in Files)
                {
                    var dest = Path.Combine(ModelDir, f.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(dest)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    var part = dest + ".part";
                    using (var resp = await http.GetAsync(BaseUrl + f, HttpCompletionOption.ResponseHeadersRead))
                    {
                        resp.EnsureSuccessStatusCode();
                        long total = resp.Content.Headers.ContentLength ?? 0, got = 0;
                        await using var src = await resp.Content.ReadAsStreamAsync();
                        await using (var fs = File.Create(part))
                        {
                            var buf = new byte[1 << 16];
                            int n, lastPct = -1;
                            while ((n = await src.ReadAsync(buf)) > 0)
                            {
                                await fs.WriteAsync(buf.AsMemory(0, n));
                                got += n;
                                int pct = total > 0 ? (int)(got * 100 / total) : 0;
                                if (pct != lastPct && pct % 5 == 0)
                                {
                                    lastPct = pct;
                                    State = $"ينزّل النموذج… {Path.GetFileName(f)} {pct}%";
                                    changed?.Invoke();
                                }
                            }
                        }
                    }
                    File.Move(part, dest, true);
                }
            }
            State = "يحمّل…";
            changed?.Invoke();
            await Task.Run(Load);
        }
        catch (Exception ex) { State = "ما اشتغل: " + ex.Message; }
        changed?.Invoke();
    }

    public void Load()
    {
        if (Ready) return;
        if (!ModelPresent) { State = "النموذج مو منزّل"; return; }
        State = "يحمّل…";

        using (var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(ModelDir, "tokenizer.json"))))
        {
            var vocab = doc.RootElement.GetProperty("model").GetProperty("vocab");
            var list = new List<string>(vocab.GetArrayLength());
            var dict = new Dictionary<string, (int, float)>(vocab.GetArrayLength());
            int i = 0;
            foreach (var e in vocab.EnumerateArray())
            {
                var p = e[0].GetString()!;
                list.Add(p);
                dict.TryAdd(p, (i, (float)e[1].GetDouble()));
                maxPieceLen = Math.Max(maxPieceLen, p.Length);
                i++;
            }
            idToPiece = list.ToArray();
            pieces = dict;
        }
        langToken = pieces[">>ara<<"].id;            // النموذج يحتاج يعرف اللغة: العربية الفصحى
        pad = pieces.TryGetValue("<pad>", out var pd) ? pd.id : idToPiece.Length - 1;

        var opt = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
        };
        // جدول المفردات (٦٢ ألف كلمة) مضغوط، وبدون هذا ينفك ضغطه مع كل كلمة (~٢٠ms). كذا ينفك مرة وحدة وقت التحميل
        opt.AddSessionConfigEntry("session.disable_quant_qdq", "1");
        // بدون هذا خيوط النموذج تشغل المعالج وهي تنتظر، وتاخذ من أداء اللعبة
        opt.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        encoder = new InferenceSession(Path.Combine(ModelDir, Files[1]), opt);
        decoder = new InferenceSession(Path.Combine(ModelDir, Files[2]), opt);
        // past_key_values.0.decoder.key ← present.0.decoder.key
        pastNames = decoder.InputMetadata.Keys.Where(k => k.StartsWith("past_key_values.")).ToArray();
        decoderInputs = new[] { "input_ids", "encoder_attention_mask", "encoder_hidden_states", "use_cache_branch" }
            .Concat(pastNames).ToArray();
        decoderOutputs = pastNames.Select(k => k.Replace("past_key_values", "present")).Prepend("logits").ToArray();
        TranslateSentence("Hello there.", CancellationToken.None);          // تسخين
        Ready = true;
        State = "جاهز";
    }

    /// <summary>كلمة كاملة معروفة بمعجم النموذج؟ null إذا المعجم لسا ما تحمّل.</summary>
    public bool? Knows(string word) => Ready ? pieces.ContainsKey("▁" + word) : null;

    public async Task<string?[]?> TranslateAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        if (!Ready) return null;
        return await Task.WhenAll(texts.Select(async t =>
        {
            try { return (string?)await TranslateAsync(t, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return null; }
        }));
    }

    /// <summary>يترجم نص (جملة أو أكثر). النموذج مدرّب على جمل مفردة، فنقسمه ونترجمها بالتوازي.</summary>
    async Task<string> TranslateAsync(string text, CancellationToken ct)
    {
        var parts = SentenceSplit.Split(text.Trim()).Where(s => s.Length > 0);
        var done = await Task.WhenAll(parts.Select(async s =>
        {
            await slots.WaitAsync(ct);
            try { return await Task.Run(() => TranslateSentence(s, ct), ct); }
            finally { slots.Release(); }
        }));
        return string.Join(" ", done).Trim();
    }

    string TranslateSentence(string sentence, CancellationToken ct)
    {
        var src = Encode(sentence);
        int n = src.Count;
        using var opts = new RunOptions();
        using var ids = OrtValue.CreateTensorValueFromMemory(src.Select(x => (long)x).ToArray(), new long[] { 1, n });
        using var mask = OrtValue.CreateTensorValueFromMemory(Enumerable.Repeat(1L, n).ToArray(), new long[] { 1, n });
        using var encOut = encoder!.Run(opts, new[] { "input_ids", "attention_mask" }, new[] { ids, mask }, encoder.OutputNames);

        // فك الترميز (greedy): كل خطوة نختار أعلى كلمة، لين نهاية الجملة.
        // أول خطوة بدون ذاكرة، وبعدها نمرر الكلمة الأخيرة بس مع ذاكرة اللي قبلها
        using var empty = OrtValue.CreateTensorValueFromMemory(Array.Empty<float>(), new long[] { 1, 8, 0, 64 });
        using var no = OrtValue.CreateTensorValueFromMemory(new[] { false }, new long[] { 1 });
        using var yes = OrtValue.CreateTensorValueFromMemory(new[] { true }, new long[] { 1 });
        IDisposableReadOnlyCollection<OrtValue>? first = null, prev = null;
        var outIds = new List<long>();
        long token = pad;
        int maxLen = Math.Min(256, n * 2 + 10);
        try
        {
            for (int step = 0; step < maxLen; step++)
            {
                ct.ThrowIfCancellationRequested();
                using var dIn = OrtValue.CreateTensorValueFromMemory(new[] { token }, new long[] { 1, 1 });
                var inputs = new List<OrtValue>(decoderInputs.Length) { dIn, mask, encOut[0], first == null ? no : yes };
                for (int i = 0; i < pastNames.Length; i++)
                    // ذاكرة الجملة الأصلية (encoder) ما تتغير: نستخدم حقت أول خطوة دايم
                    inputs.Add(first == null ? empty : (pastNames[i].Contains(".encoder.") ? first : prev!)[i + 1]);
                var res = decoder!.Run(opts, decoderInputs, inputs, decoderOutputs);
                if (prev != null && prev != first) prev.Dispose();
                prev = res;
                first ??= res;

                var logits = res[0].GetTensorDataAsSpan<float>();
                int best = 0;
                float bestScore = float.NegativeInfinity;
                for (int v = 0; v < logits.Length; v++)
                    if (logits[v] > bestScore && v != pad) { bestScore = logits[v]; best = v; }   // ممنوع يطلع <pad>
                if (best == Eos) break;
                outIds.Add(token = best);
            }
            return Decode(outIds);
        }
        finally
        {
            if (prev != first) prev?.Dispose();
            first?.Dispose();
        }
    }

    // ---------------- tokenizer (SentencePiece Unigram) ----------------
    List<int> Encode(string text)
    {
        var ids = new List<int> { langToken };
        foreach (var word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            ids.AddRange(Viterbi("▁" + word));
        ids.Add(Eos);
        return ids;
    }

    /// <summary>أفضل تقسيم للكلمة لقطع من المعجم (أعلى مجموع احتمالات).</summary>
    List<int> Viterbi(string w)
    {
        int n = w.Length;
        var best = new float[n + 1];
        var from = new int[n + 1];
        var piece = new int[n + 1];
        Array.Fill(best, float.NegativeInfinity);
        best[0] = 0;
        for (int i = 0; i < n; i++)
        {
            if (float.IsNegativeInfinity(best[i])) continue;
            bool any = false;
            for (int len = 1; len <= Math.Min(maxPieceLen, n - i); len++)
            {
                if (!pieces.TryGetValue(w.Substring(i, len), out var p)) continue;
                if (p.id == Unk || p.id == langToken) continue;
                any |= len == 1;
                float s = best[i] + p.score;
                if (s > best[i + len]) { best[i + len] = s; from[i + len] = i; piece[i + len] = p.id; }
            }
            if (!any && best[i] + UnkScore > best[i + 1])      // حرف مو بالمعجم
            {
                best[i + 1] = best[i] + UnkScore; from[i + 1] = i; piece[i + 1] = Unk;
            }
        }
        var result = new List<int>();
        for (int k = n; k > 0; k = from[k]) result.Add(piece[k]);
        result.Reverse();
        // نجمع <unk> المتتالية بوحدة
        return result.Where((id, idx) => !(id == Unk && idx > 0 && result[idx - 1] == Unk)).ToList();
    }

    string Decode(IEnumerable<long> ids)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var id in ids)
        {
            if (id == Unk || id == pad || id >= idToPiece.Length) continue;
            var p = idToPiece[id];
            if (p.StartsWith(">>")) continue;
            sb.Append(p);
        }
        return sb.ToString().Replace('▁', ' ').Trim();
    }
}
