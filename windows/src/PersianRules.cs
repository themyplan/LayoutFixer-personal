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
/// On top of that, a conservative guess layer: a word the rules do not know
/// and that is not a known correct word (fa_50k frequency list, already
/// shipped for layout detection) gets the nearest common word suggested
/// when the edit is cheap (same-sound letter, missing و after خ, swapped
/// letters in a common word) -- e.g. خاستم -> خواستم, سابت -> ثابت,
/// خاهر -> خواهر. Valid words (Hazm word list) and names are left alone.
/// Typographic rules (Arabic ي/ك, double spaces, space before punctuation,
/// Persian punctuation) follow Persian-Typo-Fixer/Desktop by TheGreatAzizi
/// (MIT; see THIRD_PARTY_NOTICES.md). Everything is suggestion-only: the
/// popup shows it and Tab applies it, nothing is auto-fixed.
sealed class PersianRules
{
    const string Z = "\u200c";                       // half-space (ZWNJ)
    const string L = "ء-غف-يپچژکگۀی";               // Persian/Arabic letters
    const string M = "\u064b-\u0655\u0670";         // vowel marks
    const string W = "[" + L + "][" + L + M + "]*"; // a word

    readonly HashSet<string> loose, wine, half, pairs, keep;
    readonly Dictionary<string, HashSet<string>> tails = new();
    readonly Dictionary<string, string> wrong, miWrong, near = new(), joined = new();
    /// Known correct words: corrections the rules themselves produce.
    readonly HashSet<string> correct = new();
    /// Common Persian words by frequency rank (fa_50k.txt, lower = commoner).
    readonly Dictionary<string, int> faRank = new();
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
    static readonly Regex DoubleSpaceRe = new("[ \u00a0]{2,}", RegexOptions.Compiled);
    // . and : are excluded: "فایل .env" and "ساعت ۱۲ : ۳۰" must stay untouched.
    static readonly Regex SpaceBeforePunctRe = new("[ \u00a0]+(?=[،؛؟!])", RegexOptions.Compiled);
    static readonly Regex SpaceBeforeLatinPunctRe = new("(?<=[ء-ی\u200c])[ \u00a0]+(?=[,;?])", RegexOptions.Compiled);
    static readonly Regex LatinPunctRe = new("(?<=[ء-ی\u200c])[?,;]", RegexOptions.Compiled);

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
            foreach (var v in wrong.Values) if (v.Length > 0) correct.Add(Bare(v));
            foreach (var v in miWrong.Values) if (v.Length > 0) correct.Add(Bare(v));
            foreach (var v in near.Values) correct.Add(Bare(v));
            foreach (var v in joined.Values) correct.Add(Bare(v));
            foreach (var v in loose) correct.Add(v);
            foreach (var v in wine) correct.Add(v);
            foreach (var v in half) correct.Add(v);
            var faPath = Path.Combine(directory, "fa_50k.txt");
            if (File.Exists(faPath))
            {
                int rank = 0;
                foreach (var line in File.ReadLines(faPath))
                {
                    var w = Bare(line.Split(' ')[0]);
                    if (w.Length > 0) faRank.TryAdd(w, rank);
                    rank++;
                }
            }
            // Real Persian word list (Hazm, MIT): valid words are never guessed at.
            var hazmPath = Path.Combine(directory, "hazm-words.dat");
            if (File.Exists(hazmPath))
                foreach (var line in File.ReadLines(hazmPath))
                {
                    var w = Bare(line.Split('\t')[0]);
                    if (w.Length > 0) correct.Add(w);
                }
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
            if (wrong.TryGetValue(b0, out var correction))
            {
                // Empty correction = Ghalatyab marked it unsafe to fix.
                // Only a same-sound guess at a very common word may still
                // be suggested (سابت -> ثابت); nothing riskier.
                if (correction.Length == 0)
                {
                    if (Guess(b0, strict: true) is { } safe) { fixedCount++; return safe; }
                    return w;
                }
                fixedCount++; return correction;
            }
            // Guess layer: unknown word, not a known correct word.
            if (Guess(b0) is { } guess) { fixedCount++; return guess; }
            return w;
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
        text = string.Concat(parts);
        // Typographic rules (Persian-Typo-Fixer, MIT): only in Persian text.
        if (text.Any(c => c >= '\u0600' && c <= '\u06ff'))
        {
            text = DoubleSpaceRe.Replace(text, m => { fixedCount++; return " "; });
            text = SpaceBeforePunctRe.Replace(text, m => { fixedCount++; return ""; });
            text = SpaceBeforeLatinPunctRe.Replace(text, m => { fixedCount++; return ""; });
            text = LatinPunctRe.Replace(text, m =>
            {
                fixedCount++;
                return m.Value switch { "?" => "؟", "," => "،", _ => "؛" };
            });
        }
        return (text, fixedCount);
    }

    // Same-sound letter groups: swapping inside a group is a cheap edit.
    static readonly string[] SoundGroups = ["زذضظ", "سصث", "تط", "هح", "غق"];
    // اعآ swaps are riskier (جعفری -> جافری): higher cost, common words only.
    const string RiskyGroup = "اعآ";

    bool KnownCorrect(string w) =>
        correct.Contains(w) || (faRank.TryGetValue(w, out var r) && r < 30000);

    /// Nearest common word for an unknown word, or null. Only cheap edits
    /// (cost <= 2) count, ranked by cost then frequency, so names and rare
    /// correct words are usually left alone. Candidate generation is a few
    /// hundred hash lookups at most: safe inside the keyboard hook.
    string? Guess(string w, bool strict = false)
    {
        if (w.Length < 4 || faRank.Count == 0 || KnownCorrect(w)) return null;
        string? best = null;
        int bestScore = int.MaxValue;
        void Consider(string candidate, int cost)
        {
            if (candidate == w || !faRank.TryGetValue(candidate, out var rank) ||
                rank >= (strict ? 2000 : 20000)) return;
            int score = cost * 100000 + rank;
            if (score < bestScore) { bestScore = score; best = candidate; }
        }
        // Same-sound substitution (سابت -> ثابت).
        for (int i = 0; i < w.Length; i++)
        {
            foreach (var group in SoundGroups)
                if (group.Contains(w[i]))
                    foreach (char c in group)
                        if (c != w[i]) Consider(w[..i] + c + w[(i + 1)..], 1);
            if (!strict && RiskyGroup.Contains(w[i]))
                foreach (char c in RiskyGroup)
                    if (c != w[i] && faRank.TryGetValue(w[..i] + c + w[(i + 1)..], out var rr) && rr < 5000)
                        Consider(w[..i] + c + w[(i + 1)..], 2);
        }
        // Missing و after خ only (خاستم -> خواستم, خاهر -> خواهر). Free
        // soft-letter insertion/deletion guessed at names (شیما -> شما,
        // فریبا -> فریب), so it is deliberately not offered.
        for (int i = 0; i + 1 < w.Length && !strict; i++)
            if (w[i] == 'خ') Consider(w[..(i + 1)] + 'و' + w[(i + 1)..], 2);
        // Swapped neighbours, common words only (شایان must not -> شاینا).
        for (int i = 0; i + 1 < w.Length && !strict; i++)
            if (w[i] != w[i + 1] && faRank.TryGetValue(w[..i] + w[i + 1] + w[i] + w[(i + 2)..], out var sr) && sr < 5000)
                Consider(w[..i] + w[i + 1] + w[i] + w[(i + 2)..], 2);
        return best;
    }
}
