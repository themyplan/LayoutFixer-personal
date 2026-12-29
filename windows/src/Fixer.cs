using System.Globalization;
using System.Runtime.InteropServices;

namespace LayoutFixer;

sealed record Key(uint Vk, uint Scan, bool Shift, string Typed);

/// Tracks what you type, spots wrong-layout words, and fixes them on Tab.
/// Same behaviour as the Mac version's Fixer.
sealed class Fixer
{
    const uint VK_BACK = 0x08, VK_TAB = 0x09, VK_RETURN = 0x0D, VK_ESCAPE = 0x1B, VK_SPACE = 0x20, VK_DELETE = 0x2E;
    static readonly HashSet<uint> ResetKeys = [VK_RETURN, VK_ESCAPE, VK_DELETE, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28];
    static readonly HashSet<uint> ModifierKeys = [0x10, 0x11, 0x12, 0x14, 0x5B, 0x5C, 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5];

    readonly Dictionaries dicts;
    readonly PersianRules persian;
    readonly Popup popup;
    readonly Control ui;
    readonly System.Windows.Forms.Timer hideTimer = new() { Interval = 10_000 };
    public bool Enabled = true;
    public bool PersianEnabled = true;

    List<Key> word = [];
    /// The word finished just before `word`, if only a single space separates them.
    List<Key> previous = [];
    /// Keystrokes from the first wrong word up to now, while the popup is showing.
    List<Key> run = [];
    IntPtr runHkl;
    int runWords;
    /// True while the popup is a Persian spelling/half-space suggestion
    /// (Ghalatyab rules) rather than a wrong-layout one. No layout switch.
    bool persianRun;
    /// Typed context before the Persian run (previous words). The Ghalatyab
    /// neighbour/keep rules need it: Fix must run on prefix+run, never on
    /// the run alone, or e.g. چرخه حیاط loses its correction and
    /// باج می گزارم is wrongly "fixed" to می‌گذارم.
    string persianPrefix = "";
    /// Recent typed keystrokes (words and spaces), for Persian context rules.
    List<Key> recent = [];

    public Fixer(Dictionaries dicts, PersianRules persian, Popup popup, Control ui)
    {
        this.dicts = dicts;
        this.persian = persian;
        this.popup = popup;
        this.ui = ui;
        hideTimer.Tick += (_, _) => Reset();
    }

    public void Reset()
    {
        word.Clear();
        previous.Clear();
        run.Clear();
        recent.Clear();
        persianRun = false;
        persianPrefix = "";
        runHkl = IntPtr.Zero;
        runWords = 0;
        hideTimer.Stop();
        popup.HideIt();
    }

    /// Returns true to swallow the key.
    public bool HandleKey(Native.KBDLLHOOKSTRUCT k)
    {
        if (!Enabled) return false;
        uint vk = k.vkCode;
        if (ModifierKeys.Contains(vk)) return false;
        // Ctrl+Shift+2 on the legacy Persian layout types a half-space (ZWNJ),
        // like Shift+Space on the standard layout: part of the word.
        if (vk == 0x32 && Native.IsDown(0x11) && Native.IsDown(0x10) &&
            Layouts.Current() is { Lang: "fa" } faLegacy &&
            faLegacy.Character(vk, k.scanCode, true, ctrl: true) == "\u200c")
        {
            var zwnj = new Key(vk, k.scanCode, true, "\u200c");
            word.Add(zwnj);
            recent.Add(zwnj);
            if (run.Count > 0) { run.Add(zwnj); Refresh(); }
            return false;
        }
        if (Native.IsDown(0x11) || Native.IsDown(0x12) || Native.IsDown(0x5B) || Native.IsDown(0x5C)) { Reset(); return false; }

        if (vk == VK_TAB)
        {
            if (run.Count > 0) { Apply(); return true; }
            Reset();
            return false;
        }
        if (ResetKeys.Contains(vk)) { Reset(); return false; }
        if (vk == VK_BACK)
        {
            if (word.Count > 0) word.RemoveAt(word.Count - 1);
            if (recent.Count > 0) recent.RemoveAt(recent.Count - 1);
            if (run.Count > 0)
            {
                run.RemoveAt(run.Count - 1);
                if (run.Count == 0) Reset(); else Refresh();
            }
            return false;
        }
        if (vk == VK_SPACE)
        {
            // Shift+Space on the Persian layout types a half-space (ZWNJ):
            // that is part of the word, not a word break.
            bool shiftDown = Native.IsDown(0x10);
            if (shiftDown && Layouts.Current() is { Lang: "fa" } fa &&
                fa.Character(vk, k.scanCode, true) == "\u200c")
            {
                var zwnj = new Key(vk, k.scanCode, true, "\u200c");
                word.Add(zwnj);
                recent.Add(zwnj);
                if (run.Count > 0) { run.Add(zwnj); Refresh(); }
                return false;
            }
            var space = new Key(vk, k.scanCode, false, " ");
            recent.Add(space);
            if (run.Count > 0) run.Add(space);
            FinishWord(space);
            return false;
        }

        var current = Layouts.Current();
        bool shift = Native.IsDown(0x10);
        var typed = current?.Character(vk, k.scanCode, shift);
        if (string.IsNullOrEmpty(typed) || typed.Any(char.IsControl)) { Reset(); return false; }
        var key = new Key(vk, k.scanCode, shift, typed);
        word.Add(key);
        recent.Add(key);
        TrimRecent();
        if (run.Count > 0) { run.Add(key); Refresh(); }
        return false;
    }

    void FinishWord(Key space)
    {
        var finished = word.ToList();
        try
        {
            if (Layouts.Current() is not { } current) return;
            if (word.Count == 0)
            {
                // A second space in a row: let the Persian typographic
                // rules suggest collapsing it.
                if (run.Count == 0 && PersianEnabled && current.Lang == "fa")
                    CheckPersian(current);
                return;
            }
            if (run.Count > 0)
            {
                // Already suggesting: keep extending, unless you switched layouts.
                runWords++;
                if (current.Hkl != runHkl || runWords > 12) Reset(); else Refresh();
                return;
            }
            if (Layouts.Other(current) is not { } other) return;
            if (LooksWrong(word, current, other))
            {
                // A short word just before (like هد -> "in") is usually part of the same mistake.
                var before = LooksWrong(previous, current, other, 1) ? [.. previous, space] : new List<Key>();
                run = [.. before, .. word, space];
                runHkl = current.Hkl;
                runWords = 1;
                Refresh();
            }
            else if (PersianEnabled && current.Lang == "fa")
            {
                CheckPersian(current);
            }
        }
        finally
        {
            word.Clear();
            previous = finished;
        }
    }

    void TrimRecent()
    {
        // Keep only the last few words of context for the Persian rules.
        while (recent.Count > 0 && recent.Sum(k => k.Typed.Length) > 240)
        {
            int cut = recent.FindIndex(k => k.Typed == " ");
            if (cut < 0) break;
            recent.RemoveRange(0, cut + 1);
        }
    }

    /// Runs the Ghalatyab rules over the recent text. Suggests a fix only
    /// when the correction touches the word just finished or the one before
    /// it (half-space and neighbour rules), never older text.
    void CheckPersian(Layout current)
    {
        if (!persian.Loaded) return;
        var text = string.Concat(recent.Select(k => k.Typed));
        var (suggestion, trimTo) = SuggestPersian(persian, text);
        if (suggestion == null)
        {
            // An older mistake only: drop it from the context so it cannot
            // block suggestions for the rest of the sentence.
            if (trimTo > 0)
            {
                int pos = 0, keyIndex = 0;
                while (keyIndex < recent.Count && pos < trimTo)
                    pos += recent[keyIndex++].Typed.Length;
                recent.RemoveRange(0, keyIndex);
            }
            return;
        }
        int segmentStart = suggestion.Value.Prefix.Length;
        int p = 0, ki = 0;
        while (ki < recent.Count && p < segmentStart)
            p += recent[ki++].Typed.Length;
        run = recent.Skip(ki).ToList();
        persianPrefix = suggestion.Value.Prefix;
        persianRun = true;
        runHkl = current.Hkl;
        runWords = 1;
        Refresh();
    }

    internal readonly record struct PersianSuggestion(string Prefix, string Run, string FixedRun);

    /// Pure core of CheckPersian, also used by --test-fa-live. `text` is the
    /// recent typed text ending with the space just pressed. Returns the
    /// suggestion (context prefix + run + corrected run) or null; TrimTo is
    /// the offset to drop from the context when only an older word is wrong.
    internal static (PersianSuggestion? Suggestion, int TrimTo) SuggestPersian(PersianRules persian, string text)
    {
        var (fixedText, count) = persian.Fix(text);
        if (count == 0 || fixedText == text) return (null, 0);
        int diff = 0;
        while (diff < Math.Min(text.Length, fixedText.Length) && text[diff] == fixedText[diff]) diff++;
        var starts = new List<int> { 0 };
        int trimmedEnd = text.TrimEnd().Length;
        for (int i = 0; i < trimmedEnd - 1; i++)
            if (text[i] == ' ') starts.Add(i + 1);
        int lastStart = starts[^1];
        int prevStart = starts.Count > 1 ? starts[^2] : 0;
        // Even when the first difference is an older word, a correction in
        // the last two words must still be suggested (no sentence lockup).
        int segmentStart = diff >= lastStart ? lastStart : prevStart;
        // Word the first difference belongs to. A compound/punctuation fix
        // diffs on the space before that word's second half ("برنامه نویس
        // آمد", "سلام ، دوست"): the segment must start at the whole word,
        // or the popup shows a partial "نویس آمد" -> "‌نویس آمد".
        int diffWordStart = starts.Last(st => st <= diff);
        // An error a few words back (sentence start in a short sentence:
        // "بزارن روی میز", "میزارم و نمیزارن", "کتاب خانه بزرگ است") is
        // still suggested whole; a much older one is not (lockup guard).
        if (diff < segmentStart && diffWordStart >= starts[Math.Max(0, starts.Count - 4)])
            segmentStart = diffWordStart;
        string prefix = text[..segmentStart];
        string runText = text[segmentStart..];
        var fixedRun = FixedRun(persian, prefix, runText);
        if ((fixedRun == null || fixedRun == runText) && segmentStart > diffWordStart &&
            diffWordStart >= starts[Math.Max(0, starts.Count - 4)])
        {
            // No correction in the last words: fall back to the older
            // error itself instead of suggesting nothing.
            segmentStart = diffWordStart;
            prefix = text[..segmentStart];
            runText = text[segmentStart..];
            fixedRun = FixedRun(persian, prefix, runText);
        }
        if (fixedRun == null || fixedRun == runText)
            return (null, diff < prevStart ? prevStart : 0);
        return (new PersianSuggestion(prefix, runText, fixedRun), 0);
    }

    /// Corrects prefix+run together (neighbour/keep rules need the left
    /// context) and returns only the corrected run part. The prefix itself
    /// is never replaced, so its own corrections are only used to locate
    /// where the run part starts in the corrected text. Null when that
    /// boundary cannot be located safely.
    internal static string? FixedRun(PersianRules persian, string prefix, string runText)
    {
        var fixedFull = persian.Fix(prefix + runText).Text;
        var fixedPrefix = persian.Fix(prefix).Text;
        return fixedFull.StartsWith(fixedPrefix, StringComparison.Ordinal) ? fixedFull[fixedPrefix.Length..] : null;
    }

    bool LooksWrong(List<Key> keys, Layout current, Layout other, int minLetters = 3) =>
        keys.Count > 0 && dicts.IsMistake(string.Concat(keys.Select(k => k.Typed)), current.Lang, Convert(keys, other), minLetters);

    static string Convert(IEnumerable<Key> keys, Layout layout) =>
        string.Concat(keys.Select(k => k.Vk == VK_SPACE ? " " : layout.Character(k.Vk, k.Scan, k.Shift) ?? k.Typed));

    Layout? Target() => Layouts.Current() is { } c ? Layouts.Other(c) : null;

    void Refresh()
    {
        var typed = string.Concat(run.Select(k => k.Typed)).Trim();
        if (persianRun)
        {
            string runText0 = string.Concat(run.Select(k => k.Typed));
            var fixedRun = FixedRun(persian, persianPrefix, runText0);
            // Compare untrimmed: a double-space fix differs only in spaces,
            // so a Trim() comparison would cancel its own suggestion.
            if (fixedRun == null || fixedRun == runText0)
            {
                run.Clear();
                persianRun = false;
                persianPrefix = "";
                hideTimer.Stop();
                popup.HideIt();
                return;
            }
            string fixedText = fixedRun.Trim();
            // Spacing-only fix (double space): show ␣ markers, otherwise
            // the popup would look like it suggests the same text.
            string runText = string.Concat(run.Select(k => k.Typed));
            popup.ShowSuggestion(
                typed == fixedText ? runText.Replace(" ", "␣") : typed,
                typed == fixedText ? fixedRun!.Replace(" ", "␣") : fixedText,
                "fa", "fa", "غلط‌یاب");
        }
        else
        {
            if (Layouts.Current() is not { } current || Layouts.Other(current) is not { } target) return;
            popup.ShowSuggestion(typed, Convert(run, target).Trim(), current.Lang, target.Lang);
        }
        hideTimer.Stop();
        hideTimer.Start();
    }

    void Apply()
    {
        Layout? target = null;
        string text;
        if (persianRun)
        {
            var fixedRun = FixedRun(persian, persianPrefix, string.Concat(run.Select(k => k.Typed)));
            if (fixedRun == null) { Reset(); return; }
            text = fixedRun;
        }
        else
        {
            if (Target() is not { } t) { Reset(); return; }
            target = t;
            text = Convert(run, target);
        }
        int deletes = run.Sum(k => new StringInfo(k.Typed).LengthInTextElements);
        var window = Native.GetForegroundWindow();
        Reset();
        // Inject after the hook returns, so the Tab is fully swallowed first.
        ui.BeginInvoke(() =>
        {
            if (target != null)
                Native.PostMessage(window, Native.WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, target.Hkl);
            var inputs = new List<Native.INPUT>();
            for (int i = 0; i < deletes; i++) { inputs.Add(KeyInput((ushort)VK_BACK, 0, 0)); inputs.Add(KeyInput((ushort)VK_BACK, 0, Native.KEYEVENTF_KEYUP)); }
            foreach (char ch in text)
            {
                inputs.Add(KeyInput(0, ch, Native.KEYEVENTF_UNICODE));
                inputs.Add(KeyInput(0, ch, Native.KEYEVENTF_UNICODE | Native.KEYEVENTF_KEYUP));
            }
            var array = inputs.ToArray();
            Native.SendInput((uint)array.Length, array, Marshal.SizeOf<Native.INPUT>());
        });
    }

    static Native.INPUT KeyInput(ushort vk, ushort scan, uint flags) => new()
    {
        type = Native.INPUT_KEYBOARD,
        u = new Native.InputUnion { ki = new Native.KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags, dwExtraInfo = Native.Marker } },
    };
}
