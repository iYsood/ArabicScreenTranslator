using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ArabicScreenTranslator;

/// <summary>
/// مترجم محلي على المعالج: نموذج opus-mt-en-ar (جامعة هلسنكي) بصيغة ONNX مضغوطة.
/// ~١٠٠–٣٠٠ms للجملة، بدون إنترنت وما ينحظر. جودته أقل من Google/Claude،
/// فيُعرض فورًا وبعدين تستبدله ترجمة Google أو Claude الأدق لما توصل.
/// </summary>
sealed class LocalTranslator : IEngine
{
    public static readonly string ModelDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ArabicScreenTranslator", "models", "opus-mt-en-ar");

    /// <summary>ملفات النموذج (المسار داخل المستودع على Hugging Face).</summary>
    public static readonly string[] Files =
    {
        "tokenizer.json", "onnx/encoder_model_quantized.onnx", "onnx/decoder_model_quantized.onnx",
    };

    const int Eos = 0, Unk = 1;
    const float UnkScore = -20f;
    static readonly Regex SentenceSplit = new(@"(?<=[.!?…])\s+(?=\S)", RegexOptions.Compiled);

    InferenceSession? encoder, decoder;
    Dictionary<string, (int id, float score)> pieces = new();
    string[] idToPiece = Array.Empty<string>();
    int maxPieceLen, langToken, pad;
    readonly object runLock = new();

    public string Name => "المترجم المحلي";
    public bool Ready => encoder != null;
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
        encoder = new InferenceSession(Path.Combine(ModelDir, Files[1]), opt);
        decoder = new InferenceSession(Path.Combine(ModelDir, Files[2]), opt);
        Translate("Hello.");          // تسخين
        State = "جاهز";
    }

    public Task<string?[]?> TranslateAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
        Task.Run<string?[]?>(() =>
        {
            if (!Ready) return null;
            var outList = new string?[texts.Count];
            for (int i = 0; i < texts.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                try { outList[i] = Translate(texts[i]); } catch { outList[i] = null; }
            }
            return outList;
        }, ct);

    /// <summary>يترجم نص (جملة أو أكثر). النموذج مدرّب على جمل مفردة، فنقسمه.</summary>
    public string Translate(string text)
    {
        var parts = SentenceSplit.Split(text.Trim()).Where(s => s.Length > 0);
        return string.Join(" ", parts.Select(TranslateSentence)).Trim();
    }

    string TranslateSentence(string sentence)
    {
        var src = Encode(sentence);
        int n = src.Count;
        var ids = new DenseTensor<long>(src.Select(x => (long)x).ToArray(), new[] { 1, n });
        var mask = new DenseTensor<long>(Enumerable.Repeat(1L, n).ToArray(), new[] { 1, n });

        lock (runLock)
        {
            using var encOut = encoder!.Run(new[]
            {
                NamedOnnxValue.CreateFromTensor("input_ids", ids),
                NamedOnnxValue.CreateFromTensor("attention_mask", mask),
            });
            var hidden = encOut.First().AsTensor<float>().ToDenseTensor();

            // فك الترميز (greedy): كل خطوة نختار أعلى كلمة، لين نهاية الجملة
            var outIds = new List<long> { pad };
            int maxLen = Math.Min(256, n * 2 + 10);
            for (int step = 0; step < maxLen; step++)
            {
                var dIn = new DenseTensor<long>(outIds.ToArray(), new[] { 1, outIds.Count });
                using var decOut = decoder!.Run(new[]
                {
                    NamedOnnxValue.CreateFromTensor("input_ids", dIn),
                    NamedOnnxValue.CreateFromTensor("encoder_attention_mask", mask),
                    NamedOnnxValue.CreateFromTensor("encoder_hidden_states", hidden),
                });
                var logits = decOut.First().AsTensor<float>();
                int vocab = logits.Dimensions[2], last = outIds.Count - 1;
                int best = 0;
                float bestScore = float.NegativeInfinity;
                for (int v = 0; v < vocab; v++)
                {
                    if (v == pad) continue;                      // النموذج ممنوع يطلع <pad>
                    float s = logits[0, last, v];
                    if (s > bestScore) { bestScore = s; best = v; }
                }
                if (best == Eos) break;
                outIds.Add(best);
            }
            return Decode(outIds.Skip(1));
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
