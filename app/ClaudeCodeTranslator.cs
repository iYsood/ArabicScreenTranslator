using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ArabicScreenTranslator;

/// <summary>
/// بديل لما Google يرفض (429) أو يتأخر: يترجم عبر أداة Claude Code المثبتة عندك
/// باشتراكك (بدون مفتاح API)، بنموذج Haiku.
/// الجلسة تبقى مفتوحة (stream-json) بدل ما تنفتح مع كل جملة: يوفر ~٣٫٥ ثانية لكل ترجمة.
/// </summary>
sealed class ClaudeCodeTranslator : IEngine
{
    const string SystemPrompt =
        "You translate English screen text (movie subtitles, games, apps, menus, chat) into natural, fluent Arabic. " +
        "Translate the meaning, not word-by-word. Use standard Arabic terms for menus and buttons. " +
        "Keep numbers, names, keyboard keys and code as they are. OCR may add small typos: infer the intended words. " +
        "Every user message is a JSON array of texts; earlier messages are context only. " +
        "Reply ONLY with JSON: {\"ar\": [ ... ]} with exactly the same count and order as the latest array.";

    const int TurnsPerSession = 25;     // بعدها نبدأ جلسة جديدة عشان المحادثة ما تطول وتبطّئ

    public string Name => "Claude Code";
    public bool Ready => Available;
    public string State { get; private set; } = "أفحص…";
    public bool Installed => cli != null;
    public bool Available => cli != null && DateTime.UtcNow >= retryAt;

    readonly string? cli = FindCli();
    readonly string workDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ArabicScreenTranslator");
    readonly SemaphoreSlim gate = new(1);
    readonly List<string> optional = new() { "--safe-mode", "--no-session-persistence" };
    DateTime retryAt = DateTime.MinValue;

    Process? proc;
    StreamWriter? input;
    StringBuilder errors = new();
    int turns;

    static string? FindCli()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var cands = new List<string>
        {
            Path.Combine(home, ".local", "bin", "claude.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "claude", "claude.exe"),
        };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            cands.Add(Path.Combine(dir.Trim(), "claude.exe"));
        return cands.FirstOrDefault(File.Exists);
    }

    ProcessStartInfo Psi(IEnumerable<string> args)
    {
        Directory.CreateDirectory(workDir);     // مجلد فاضي: ما يقرأ ملفات أي مشروع
        var psi = new ProcessStartInfo(cli!)
        {
            WorkingDirectory = workDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // لازم يستخدم اشتراكك، مو مفتاح API ينحاسب عليه
        foreach (var k in new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL" })
            psi.Environment.Remove(k);
        return psi;
    }

    // ---------------- الحالة (بدون ما يستهلك من اشتراكك) ----------------
    public async Task<string> StatusAsync() => State = await CheckAsync();

    async Task<string> CheckAsync()
    {
        if (cli == null) return "غير مثبت";
        try
        {
            using var p = Process.Start(Psi(new[] { "auth", "status" }))!;
            p.StandardInput.Close();
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await p.WaitForExitAsync(cts.Token);
            var o = (await outTask + await errTask).ToLowerInvariant();
            if (p.ExitCode != 0 || Regex.IsMatch(o, @"not (logged|signed) in|no credentials|log ?in required|""loggedin"":\s*false"))
                return "لازم تسجّل دخول";
            return "جاهز";
        }
        catch { return "ما رد"; }
    }

    // ---------------- الجلسة المفتوحة ----------------
    /// <summary>يجهّز الجلسة من بدري عشان أول جملة ما تنتظر التشغيل.</summary>
    public async Task WarmUpAsync()
    {
        // Claude Code يجهّز نفسه فعليًا مع أول رسالة (~٢ ثانية)، فنرسل كلمة قصيرة من الحين
        try { await TranslateAsync(new[] { "Ready." }, CancellationToken.None); }
        catch { /* نحاول وقت الترجمة */ }
    }

    void EnsureSession()
    {
        if (proc is { HasExited: false } && turns < TurnsPerSession) return;
        StopSession();
        var args = new List<string>
        {
            "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
            "--model", "haiku", "--system-prompt", SystemPrompt, "--tools", "",
        };
        args.AddRange(optional);
        var err = errors = new StringBuilder();
        proc = Process.Start(Psi(args))!;
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (err) err.AppendLine(e.Data); };
        proc.BeginErrorReadLine();      // نفرّغ رسائل الأخطاء أول بأول عشان ما تعلق
        try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        input = proc.StandardInput;
        input.AutoFlush = true;
        turns = 0;
    }

    void StopSession()
    {
        try { input?.Close(); } catch { }
        try { if (proc is { HasExited: false }) proc.Kill(true); } catch { }
        proc?.Dispose();
        proc = null;
        input = null;
    }

    public void Shutdown()
    {
        if (gate.Wait(2000))
        {
            StopSession();
            gate.Release();
        }
        else StopSession();
    }

    public async Task<string?[]?> TranslateAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        if (!Available || texts.Count == 0) return null;
        await gate.WaitAsync(ct);          // لو الجملة اختفت وهي تنتظر دورها، تنلغي هنا
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                EnsureSession();
                var msg = JsonSerializer.Serialize(new
                {
                    type = "user",
                    message = new { role = "user", content = JsonSerializer.Serialize(texts) },
                });
                await input!.WriteLineAsync(msg);

                // بعد ما أرسلنا لازم نقرا الرد كامل (حتى لو الجملة صارت قديمة) عشان الجلسة تبقى مرتبة
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                JsonElement? result = null;
                try
                {
                    while (true)
                    {
                        var line = await proc!.StandardOutput.ReadLineAsync(timeout.Token);
                        if (line == null) break;                       // الجلسة انقفلت
                        if (!line.Contains("\"type\":\"result\"")) continue;
                        using var doc = JsonDocument.Parse(line);
                        result = doc.RootElement.Clone();
                        break;
                    }
                }
                catch (OperationCanceledException)
                {
                    StopSession();
                    retryAt = DateTime.UtcNow.AddSeconds(20);
                    return null;
                }

                if (result is not { } r)
                {
                    // انقفلت فورًا: يمكن خيار ما تعرفه هالنسخة → نشيله ونعيد
                    proc?.WaitForExit(1000);
                    string err;
                    lock (errors) err = errors.ToString();
                    StopSession();
                    var bad = Regex.Match(err, @"unknown option '?(--[\w-]+)", RegexOptions.IgnoreCase);
                    if (bad.Success && optional.Remove(bad.Groups[1].Value)) continue;
                    retryAt = DateTime.UtcNow.AddSeconds(30);
                    return null;
                }

                turns++;
                if (r.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True)
                {
                    var txt = r.TryGetProperty("result", out var rr) ? rr.GetString() ?? "" : "";
                    if (Regex.IsMatch(txt, "log ?in|credential", RegexOptions.IgnoreCase)) State = "لازم تسجّل دخول";
                    StopSession();
                    retryAt = DateTime.UtcNow.AddSeconds(30);
                    return null;
                }
                var parsed = Parse(r.TryGetProperty("result", out var res) ? res.GetString() ?? "" : "", texts.Count);
                if (turns >= TurnsPerSession)
                {
                    // نبدأ الجلسة الجاية من الحين، بالخلفية، عشان الجملة الجاية ما تنتظر
                    StopSession();
                    try { EnsureSession(); } catch { }
                }
                return parsed;
            }
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            StopSession();
            retryAt = DateTime.UtcNow.AddSeconds(30);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    static string?[]? Parse(string text, int n)
    {
        var m = Regex.Match(text, @"\{.*\}|\[.*\]", RegexOptions.Singleline);
        if (!m.Success) return null;
        try
        {
            using var doc = JsonDocument.Parse(m.Value);
            var arr = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("ar", out var a)
                ? a : doc.RootElement;
            if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() != n) return null;
            return arr.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : null).ToArray();
        }
        catch { return null; }
    }
}
