using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LayoutFixer;

/// Persian spelling and half-space correction with the Ghalatyab rules
/// (https://github.com/mallahyari/ghalatyab, MIT; see THIRD_PARTY_NOTICES.md).
/// This is a port of Ghalatyab's docs/fix.js, driven by the same rule data
/// in data/ghalatyab-rules.json: ~50k known misspellings (same-sound letters,
/// typing slips), neighbour rules for real words in the wrong place, and
/// half-space rules. Words it cannot correct safely are left untouched.
sealed class PersianRules
{
    const string Z = "\u200c";                       // half-space (ZWNJ)
    const string L = "ء-غف-يپچژکگۀی";               // Persian/Arabic letters
    const string M = "\u064b-\u0655\u0670";         // vowel marks
    const string W = "[" + L + "][" + L + M + "]*"; // a word

    readonly HashSet<string> loose, wine, half, pairs, keep;
    readonly Dictionary<string, HashSet<string>> tails = new();
    readonly Dictionary<string, string> wrong, miWrong, near = new(), joined = new();
    // Compiled once: Fix runs inside the low-level keyboard hook, where
    // Windows silently drops a hook that takes too long (~300 ms).
    static readonly Regex MarksRe = new("[" + M + "]", RegexOptions.Compiled);
    static readonly Regex LastRe = new("([" + L + M + "]+)[ \u00a0]$", RegexOptions.Compiled);
    static readonly Regex FirstRe = new("^[ \u00a0]([" + L + M + "]+)", RegexOptions.Compiled);
    static readonly Regex ArabicRe = new("[" + L + M + "]*[يك][" + L + M + "]*", RegexOptions.Compiled);
    static readonly Regex WordRe = new("(?<![" + L + M + "])" + W + "(?![" + L + Z + "])", RegexOptions.Compiled);
    static readonly Regex JoinedRe = new("([" + L + M + "]+)" + Z + "$", RegexOptions.Compiled);
    static readonly Regex OwnRe = new("ن?می[ \u00a0\u200c]$", RegexOptions.Compiled);
    static readonly Regex KeepPrefixRe = new("^(ن?می|ب|ن)", RegexOptions.Compiled);
    static readonly Regex MiContextRe = new("(^|[^ء-ی\u200cپچژکگ])ن?می[ \u00a0\u200c]$", RegexOptions.Compiled);
    static readonly Regex SplitRe = new("(" + W + "(?:" + Z + W + ")*)", RegexOptions.Compiled);
    static readonly Regex DigitBeforeRe = new("[0-9۰-۹٠-٩][ \u00a0]$", RegexOptions.Compiled);
    static readonly Regex DigitAfterRe = new("^[ \u00a0][0-9۰-۹٠-٩]", RegexOptions.Compiled);

    public bool Loaded { get; }

    public PersianRules(string directory)
    {
        loose = []; wine = []; half = []; pairs = []; keep = [];
        wrong = []; miWrong = [];
        try
        {
            var path = Path.Combine(directory, "ghalatyab-rules.json");
            if (!File.Exists(path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;
            foreach (var e in r.GetProperty("loose").EnumerateArray()) loose.Add(e.GetString()!);
            foreach (var e in r.GetProperty("after_mi").EnumerateArray()) wine.Add(e.GetString()!);
            foreach (var e in r.GetProperty("after_half").EnumerateArray()) half.Add(e.GetString()!);
            foreach (var p in r.GetProperty("after").EnumerateObject())
            {
                tails[p.Name] = [.. p.Value.EnumerateArray().Select(e => e.GetString()!)];
            }
            foreach (var p in r.GetProperty("wrong").EnumerateObject()) wrong[p.Name] = p.Value.GetString() ?? "";
            foreach (var p in r.GetProperty("mi_wrong").EnumerateObject()) miWrong[p.Name] = p.Value.GetString() ?? "";
            foreach (var e in r.GetProperty("keep").EnumerateArray())
                keep.Add(e[0].GetString() + " " + e[1].GetString());
            foreach (var e in r.GetProperty("near").EnumerateArray())
            {
                near[e[0].GetString() + e[1].GetString() + " " + e[2].GetString()] = e[3].GetString()!;
                pairs.Add(e[2].GetString()!);
            }
            foreach (var e in r.GetProperty("half_near").EnumerateArray())
                joined[e[0].GetString() + Z + e[1].GetString()] = e[2].GetString()!;
            Loaded = wrong.Count > 0;
        }
        catch { Loaded = false; }
    }

    static string Bare(string w) =>
        MarksRe.Replace(w, "").Replace('ي', 'ی').Replace('ى', 'ی').Replace('ك', 'ک');

    bool After(string w, string e)
    {
        for (int i = 0; i < w.Length - 2; i++)
            if (tails[e].Contains(w[i..])) return true;
        return false;
    }

    static string Last(string s)
    {
        var m = LastRe.Match(s);
        return m.Success ? Bare(m.Groups[1].Value) : "";
    }

    static string First(string s)
    {
        var m = FirstRe.Match(s);
        return m.Success ? Bare(m.Groups[1].Value) : "";
    }

    /// Corrects what the rules know. Returns the fixed text and how many
    /// corrections were made; marked-but-unsafe words are left as typed.
    public (string Text, int Fixed) Fix(string text)
    {
        if (!Loaded) return (text, 0);
        int fixedCount = 0;

        // Arabic ي/ك, except in Arabic text.
        text = ArabicRe.Replace(text, m =>
        {
            int at = m.Index, w = m.Length;
            var around = text[Math.Max(0, at - 48)..Math.Min(text.Length, at + w + 48)];
            if (around.Contains('ة') || around.Contains('إ') || m.Value.StartsWith("ال")) return m.Value;
            fixedCount++;
            return m.Value.Replace('ي', 'ی').Replace('ك', 'ک');
        });

        // Misspellings and neighbour rules.
        text = WordRe.Replace(text, m =>
        {
            string all = text, w = m.Value;
            int at = m.Index;
            string b0 = Bare(w);
            string left = all[Math.Max(0, at - 40)..at];
            if (pairs.Contains(b0))
            {
                string right = First(all[(at + w.Length)..Math.Min(all.Length, at + w.Length + 40)]);
                string? b = near.GetValueOrDefault("before" + Last(left) + " " + b0);
                for (int n = right.Length; b == null && n > 2; n--)
                    b = near.GetValueOrDefault("after" + right[..n] + " " + b0);
                if (b != null) { fixedCount++; return b; }
            }
            if (at > 0 && all[at - 1] == '\u200c')
            {
                var cm = JoinedRe.Match(left);
                string c = cm.Success ? Bare(cm.Groups[1].Value) : "";
                for (int i = 0; i < c.Length - 1; i++)
                    if (joined.TryGetValue(c[i..] + Z + b0, out var b)) { fixedCount++; return b; }
            }
            string own = OwnRe.Replace(left, "");
            if (keep.Contains(Last(own) + " " + b0) ||
                keep.Contains(Last(left) + " " + KeepPrefixRe.Replace(b0, "")))
                return w;
            if (miWrong.TryGetValue(b0, out var mi) &&
                MiContextRe.IsMatch(Bare(all[Math.Max(0, at - 6)..at])))
            { fixedCount++; return mi; }
            if (at > 0 && all[at - 1] == '\u200c' && !half.Contains(b0)) return w;
            if (!wrong.TryGetValue(b0, out var correction) || correction.Length == 0) return w;
            fixedCount++;
            return correction;
        });

        // Half-spaces between words separated by a single space.
        var parts = SplitRe.Split(text);
        for (int i = 1; i < parts.Length; i += 2)
        {
            string w = Bare(parts[i]);
            string? next = i + 2 < parts.Length ? parts[i + 2] : null;
            string gap = i + 1 < parts.Length ? parts[i + 1] : "";
            string before = parts[i - 1];
            static bool One(string g) => g == " " || g == "\u00a0";
            if (w == "می" || w == "نمی")
            {
                bool own = parts[i].StartsWith("مِ") ||
                    (w == "می" && (DigitBeforeRe.IsMatch(before) ||
                                   DigitAfterRe.IsMatch(gap) ||
                                   (next != null && One(gap) && wine.Contains(Bare(next)))));
                if (own) continue;
                if (next != null && One(gap)) { parts[i + 1] = Z; fixedCount++; }
            }
            else if (loose.Contains(w) ||
                     (tails.ContainsKey(w) && i > 1 && One(before) &&
                      After(Bare(parts[i - 2]).Split('\u200c').Last(), w)))
            {
                if (i > 1 && One(before)) { parts[i - 1] = Z; fixedCount++; }
            }
        }
        return (string.Concat(parts), fixedCount);
    }
}
