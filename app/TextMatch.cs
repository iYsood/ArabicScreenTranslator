namespace ArabicScreenTranslator;

/// <summary>مقارنة نصوص OCR: هل الفرق غلطة قراءة، أو الكلام تغيّر فعلًا؟</summary>
static class TextMatch
{
    /// <summary>كلمة معروفة؟ (معجم النموذج المحلي). null = ما نعرف، فما نعتبر الفرق غلطة قراءة.</summary>
    public static Func<string, bool?> Knows = _ => null;

    /// <summary>حروف وأرقام بس. علامة السؤال بالنهاية تبقى لأنها تغيّر المعنى.</summary>
    public static string Norm(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length + 2);
        foreach (var ch in s)
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            else if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
        while (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
        if (sb.Length > 0 && s.TrimEnd(' ', '"', '”', '\'', '!', ')').EndsWith('?')) sb.Append(" ?");
        return sb.ToString();
    }

    /// <summary>
    /// نفس الكلام بغلطة قراءة؟ (النصين من <see cref="Norm"/>). نرفض إذا تغيّر رقم أو كلمة معروفة:
    /// now/not و Level 10/Level 11 كلام مختلف، أما village/vil1age فغلطة قراءة.
    /// </summary>
    public static bool Same(string a, string b)
    {
        if (a == b) return true;
        if (!Similar(a, b)) return false;
        if (a.Replace(" ", "") == b.Replace(" ", "")) return true;       // فراغ زايد أو ناقص
        string[] wa = a.Split(' '), wb = b.Split(' ');
        if (wa.Length != wb.Length) return false;
        for (int i = 0; i < wa.Length; i++)
            if (wa[i] != wb[i] && !Misread(wa[i], wb[i])) return false;
        return true;
    }

    /// <summary>كم كلمة مو معروفة: القراءة اللي فيها أقل غالبًا هي الصح.</summary>
    public static int Unknown(string key) => key.Split(' ').Count(w => w != "?" && !w.All(char.IsDigit) && Knows(w) == false);

    static bool Misread(string a, string b)
    {
        if (a == "?" || b == "?" || a.All(char.IsDigit) || b.All(char.IsDigit)) return false;
        bool ka = Knows(a) ?? true, kb = Knows(b) ?? true;
        if (ka && kb) return false;
        if (Shape(a) == Shape(b)) return true;
        if (ka == kb || a.Length != b.Length) return false;             // locked/unlocked مو غلطة قراءة
        int diff = 0;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) diff++;
        return diff == 1;
    }

    /// <summary>يوحّد الحروف اللي تتشابه بالشكل ويخلط بينها OCR.</summary>
    static string Shape(string w) => w.Replace("rn", "m").Replace("vv", "w")
        .Replace('l', 'i').Replace('1', 'i').Replace('0', 'o').Replace('5', 's').Replace('8', 'b');

    /// <summary>قريبين من بعض ٩٠٪ أو أكثر (مسافة Levenshtein). القصيرة لازم تطابق بالضبط.</summary>
    public static bool Similar(string a, string b)
    {
        if (a == b) return true;
        if (Math.Min(a.Length, b.Length) < 8) return false;
        int maxEdits = Math.Max(1, Math.Max(a.Length, b.Length) / 10);
        if (Math.Abs(a.Length - b.Length) > maxEdits) return false;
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
