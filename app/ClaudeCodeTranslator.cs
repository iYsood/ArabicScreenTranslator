using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ArabicScreenTranslator;

/// <summary>
/// بديل لما Google يرفض (429) أو يتأخر: يترجم عبر أداة Claude Code المثبتة عندك
/// باشتراكك (بدون مفتاح API)، بنموذج Haiku السريع.
/// </summary>
sealed class ClaudeCodeTranslator : IEngine
{
    public string Name => "Claude Code";
    public bool Ready => Available;
    public string State { get; private set; } = "أفحص…";

    const string SystemPrompt =
        "You translate English screen text (apps, games, menus, subtitles, chat) into natural, fluent Arabic. " +
        "Translate the meaning, not word-by-word. Use standard Arabic terms for menus and buttons. " +
        "Keep numbers, brand names, file names, keyboard keys and code as they are. OCR may add small typos: " +
        "infer the intended words. All texts come from the same screen, use them as context. " +
        "Reply ONLY with JSON: {\"ar\": [ ... ]} with exactly the same count and order as the input.";

    readonly string? cli = FindCli();
    readonly string workDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ArabicScreenTranslator");
    readonly SemaphoreSlim gate = new(1);
    DateTime retryAt = DateTime.MinValue;

    // خيارات اختيارية: لو نسخة Claude Code ما تعرف واحد منها نشيله ونعيد
    readonly List<string> optional = new() { "--safe-mode", "--no-session-persistence" };

    public bool Installed => cli != null;
    public bool Available => cli != null && DateTime.UtcNow >= retryAt;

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

    /// <summary>فحص بدون ما يستهلك من اشتراكك: مثبّت؟ مسجّل دخول؟</summary>
    public async Task<string> StatusAsync() => State = await CheckAsync();

    async Task<string> CheckAsync()
    {
        if (cli == null) return "غير مثبت";
        try
        {
            var (code, stdout, stderr) = await Run(new[] { "auth", "status" }, null, TimeSpan.FromSeconds(20), default);
            var o = (stdout + stderr).ToLowerInvariant();
            if (code != 0 || Regex.IsMatch(o, @"not (logged|signed) in|no credentials|log ?in required|""loggedin"":\s*false"))
                return "لازم تسجّل دخول";
            return "جاهز";
        }
        catch { return "ما رد"; }
    }

    public async Task<string?[]?> TranslateAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        if (!Available || texts.Count == 0) return null;
        await gate.WaitAsync(ct);
        try
        {
            var payload = JsonSerializer.Serialize(texts);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var args = new List<string>
                {
                    "-p", "Translate the JSON array given on stdin. Follow the system prompt exactly.",
                    "--model", "haiku", "--output-format", "json", "--system-prompt", SystemPrompt, "--tools", "",
                };
                args.AddRange(optional);
                var (code, stdout, stderr) = await Run(args, payload, TimeSpan.FromSeconds(60), ct);
                var bad = Regex.Match(stderr, @"unknown option '?(--[\w-]+)", RegexOptions.IgnoreCase);
                if (code != 0 && bad.Success && optional.Remove(bad.Groups[1].Value))
                    continue;
                var result = Parse(stdout, texts.Count);
                if (result == null) retryAt = DateTime.UtcNow.AddSeconds(30);
                return result;
            }
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            retryAt = DateTime.UtcNow.AddSeconds(60);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    async Task<(int code, string stdout, string stderr)> Run(IEnumerable<string> args, string? stdin, TimeSpan limit,
        CancellationToken ct)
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

        using var p = Process.Start(psi)!;
        try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        if (stdin != null) await p.StandardInput.WriteAsync(stdin);
        p.StandardInput.Close();
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            throw;
        }
        return (p.ExitCode, await outTask, await errTask);
    }

    static string?[]? Parse(string stdout, int n)
    {
        string text = stdout;
        try
        {
            using var doc = JsonDocument.Parse(stdout.Trim());
            if (doc.RootElement.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True) return null;
            if (doc.RootElement.TryGetProperty("result", out var r)) text = r.GetString() ?? "";
        }
        catch { /* مو JSON: نحاول نطلع المصفوفة من النص */ }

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
