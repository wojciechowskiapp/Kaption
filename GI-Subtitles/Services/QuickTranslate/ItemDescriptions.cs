using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace GI_Subtitles.Services.QuickTranslate;

// Descriptions are sentences, so one misread letter must not lose the whole text.
// A changed word can reverse a rule. Single letters may differ inside a word,
// but two wrong letters side by side, a missing or added word
// and any different number refuse the match.
internal sealed partial class ItemDescriptions
{
    internal enum Fit { None, Start, Whole }

    private const int LettersPerError = 25;
    private const int Refused = int.MaxValue / 2;

    // Errors so far in the current word (0 to 2), doubled, plus one when the last letter was an error.
    private const int States = 6;

    // A shorter row can also be a condition under a modifier, such as "While active".
    private const int OwnRowLetters = 20;

    // WordErrors holds how many letters may differ in the word each letter belongs to.
    // Short words allow none, because one letter turns "not" into "now".
    private sealed record Entry(string Letters, byte[] WordErrors, bool[] WordStart, HashSet<string> Rules, string Translation);

    // One letter turns "cannot" into "can now" and "ever" into "never", so these must be the same on both sides.
    private static readonly string[] RuleWords = ["cannot", "never", "none", "more", "less"];

    private readonly List<Entry> _entries = [];

    internal static ItemDescriptions Load(Stream stream)
    {
        var result = new ItemDescriptions();
        if (stream == null) return result;
        foreach (var (source, translation) in JsonSerializer.Deserialize(stream, ItemGlossaryJsonContext.Default.DictionaryStringString) ?? [])
            result.Add(source, translation);
        return result;
    }

    private void Add(string source, string translation)
    {
        if (string.IsNullOrWhiteSpace(translation)) throw new JsonException("Item description has no translation.");
        var letters = new List<char>();
        var errors = new List<byte>();
        var starts = new List<bool>();
        foreach (string word in SplitNumber().Replace(source, "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
        {
            string kept = Letters(word);
            byte allowed = RuleWords.Contains(kept) ? (byte)0
                : (byte)(kept.Length switch { <= 3 => 0, < 8 => 1, _ => 2 });
            for (int i = 0; i < kept.Length; i++)
            {
                letters.Add(kept[i]);
                errors.Add(allowed);
                starts.Add(i == 0);
            }
        }
        if (letters.Count == 0) throw new JsonException("Item description has no text.");
        _entries.Add(new(string.Concat(letters), [.. errors], [.. starts], RulesIn(source), translation));
    }

    // Start means that the text opens a longer description, so the next row can complete it.
    internal (string Translation, bool Start) Find(string text)
    {
        string source = Letters(SplitNumber().Replace(text, ""));
        if (source.Length == 0) return default;
        string best = null;
        int bestErrors = Refused;
        bool start = false;
        var rules = RulesIn(text);
        foreach (var entry in _entries)
        {
            if (!rules.IsSubsetOf(entry.Rules)) continue;
            var fit = Compare(source, entry, out int errors);
            start |= fit == Fit.Start;
            if (fit != Fit.Whole || errors >= bestErrors) continue;
            best = entry.Translation;
            bestErrors = errors;
        }
        return (best, start);
    }

    private static HashSet<string> RulesIn(string text) =>
        [.. text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Select(Letters).Where(RuleWords.Contains)];

    internal bool Opens(string row)
    {
        string source = Letters(SplitNumber().Replace(row, ""));
        return source.Length >= OwnRowLetters && _entries.Exists(entry => Compare(source, entry, out _) != Fit.None);
    }

    // "9 . 0 %" is one number.
    [GeneratedRegex(@"(?<=[0-9])\s+(?=[.,%])|(?<=[0-9]\s*[.,])\s+(?=[0-9])|(?<=[-−–—])\s+(?=[0-9])")]
    private static partial Regex SplitNumber();

    // The reader often drops spaces and punctuation, so only letters and whole numbers count.
    // A number keeps its sign, decimal point and percent, because 9.0% is not 90%.
    private static string Letters(string text)
    {
        var kept = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            bool digitBefore = i > 0 && char.IsAsciiDigit(text[i - 1]);
            bool digitAfter = i + 1 < text.Length && char.IsAsciiDigit(text[i + 1]);
            if (char.IsLetterOrDigit(c)) kept.Append(char.ToLowerInvariant(c));
            else if (c is '.' or ',' && digitBefore && digitAfter) kept.Append(c);
            else if (c is '%' && digitBefore) kept.Append('%');
            else if (c is '-' or '−' or '–' or '—' && digitAfter) kept.Append('-');
        }
        return kept.ToString();
    }

    private static bool InNumber(char c) => !char.IsLetter(c);

    // Edit distance over the letters, with a limit for the text, a limit for each word
    // and a correct letter after every error.
    private static Fit Compare(string source, Entry entry, out int errors)
    {
        string key = entry.Letters;
        int limit = 1 + Math.Min(source.Length, key.Length) / LettersPerError;
        errors = Refused;
        if (source.Length > key.Length + limit) return Fit.None;

        // Row = letters of the text read so far. Band = how far the description runs ahead or behind.
        int width = 2 * limit + 1;
        Span<int> last = stackalloc int[width * States], next = stackalloc int[width * States];
        last.Fill(Refused);
        last[limit * States] = 0;
        Skip(last, 0, key, entry, limit, width);
        for (int i = 0; i < source.Length; i++)
        {
            next.Fill(Refused);
            bool alive = false;
            for (int band = 0; band < width; band++)
            {
                int at = i + band - limit;
                if (at < 0 || at > key.Length) continue;
                for (int state = 0; state < States; state++)
                {
                    int cost = last[band * States + state];
                    if (cost > limit) continue;
                    int used = state / 2;
                    bool wrong = state % 2 == 1;
                    if (at < key.Length)
                    {
                        int before = entry.WordStart[at] ? 0 : used;
                        bool same = source[i] == key[at];
                        // Nothing stands for a part of a number, and a digit stands for nothing else.
                        if (same)
                            alive |= Lower(next, band, before * 2, cost, limit);
                        else if (!wrong && !InNumber(key[at]) && !InNumber(source[i]) && before < entry.WordErrors[at])
                            alive |= Lower(next, band, (before + 1) * 2 + 1, cost + 1, limit);
                    }
                    int word = Math.Max(at - 1, 0);
                    if (!wrong && band > 0 && !InNumber(source[i]) && used < entry.WordErrors[word])
                        alive |= Lower(next, band - 1, (used + 1) * 2 + 1, cost + 1, limit);
                }
            }
            if (!alive) return Fit.None;
            Skip(next, i + 1, key, entry, limit, width);
            var swap = last;
            last = next;
            next = swap;
        }

        var fit = Fit.None;
        for (int band = 0; band < width; band++)
        {
            int at = source.Length + band - limit;
            if (at < 0 || at > key.Length) continue;
            for (int state = 0; state < States; state++)
            {
                int cost = last[band * States + state];
                if (cost > limit) continue;
                if (at < key.Length) fit = fit == Fit.None ? Fit.Start : fit;
                else if (cost < errors) { errors = cost; fit = Fit.Whole; }
            }
        }
        return fit;
    }

    // Letters of the description that the reader missed.
    private static void Skip(Span<int> row, int i, string key, Entry entry, int limit, int width)
    {
        for (int band = 0; band < width - 1; band++)
        {
            int at = i + band - limit;
            if (at < 0 || at >= key.Length || InNumber(key[at])) continue;
            for (int used = 0; used < 3; used++)
            {
                int cost = row[band * States + used * 2];
                int before = entry.WordStart[at] ? 0 : used;
                if (cost < limit && before < entry.WordErrors[at])
                    Lower(row, band + 1, (before + 1) * 2 + 1, cost + 1, limit);
            }
        }
    }

    private static bool Lower(Span<int> row, int band, int state, int cost, int limit)
    {
        if (cost > limit) return false;
        ref int cell = ref row[band * States + state];
        if (cost < cell) cell = cost;
        return true;
    }
}
