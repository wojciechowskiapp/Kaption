using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using GI_Subtitles.Core.Settings;

namespace GI_Subtitles.Services.Translation;

internal enum LearnMode { Full, Both, Words }

// Only glossary terms qualify for English and Polish pairs.
internal sealed partial class LearnWords
{
    internal const string ModeKey = "Learn.Mode";
    // Read the older switch only when ModeKey is missing.
    internal const string OldWordsOnlyKey = "Learn.WordsOnly";
    internal const string SelectionKey = "Learn.Words";

    internal LearnMode Mode { get; set; }

    internal static LearnMode SavedMode(ISettingsStore settings) => settings.Get(ModeKey, "") switch
    {
        "full" => LearnMode.Full,
        "both" => LearnMode.Both,
        "words" => LearnMode.Words,
        _ => settings.Get(OldWordsOnlyKey, false) ? LearnMode.Words : LearnMode.Full,
    };

    internal static void SaveMode(ISettingsStore settings, LearnMode mode) =>
        settings.Set(ModeKey, mode switch { LearnMode.Both => "both", LearnMode.Words => "words", _ => "full" });

    // English headwords and attested Polish forms come from
    // Learn glossaries and common game dialogue.
    private static readonly Dictionary<string, string[]> Forms = Load();
    private static readonly Dictionary<string, string[]> English = Index(Forms.Keys);
    private static readonly Dictionary<string, string[]> Polish = Index(Forms.Values.SelectMany(forms => forms));

    internal static IEnumerable<string> Terms => Forms.Keys;
    internal static bool MatchesFilter(string term, string query) =>
        term.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Forms[term].Any(form => form.Contains(query, StringComparison.OrdinalIgnoreCase));
    internal static string Example(string term) => Pair(term, Forms[term][0]);
    internal static bool Supports(TranslationStackRequest stack) =>
        stack.Source == "EN" && stack.Target == "PL";

    private readonly HashSet<string> _selection;
    internal IReadOnlySet<string> Selection => _selection;

    // Lengths and hashes avoid retaining subtitles or personal corrections. A weak reference could change the chosen word
    // when garbage collection runs.
    private (int, int, int, int) _line;
    private string _pair;
    // Prefer words seen less often in this session.
    private readonly Dictionary<string, int> _shown = new(StringComparer.Ordinal);
    private string _term;

    internal LearnWords(string selected)
    {
        _selection = (selected ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries)
            .Where(Forms.ContainsKey).ToHashSet(StringComparer.Ordinal);
    }

    internal bool SetSelected(string term, bool selected)
    {
        bool changed = selected ? _selection.Add(term) : _selection.Remove(term);
        if (changed) ChooseAgain();
        return changed;
    }

    internal void UseAll()
    {
        _selection.Clear();
        ChooseAgain();
    }

    // After a selection change, reconsider the current line without counting its prior choice.
    private void ChooseAgain()
    {
        _pair = null;
        if (_term != null) _shown[_term]--;
        _term = null;
    }

    private static Dictionary<string, string[]> Load()
    {
        using var stream = typeof(LearnWords).Assembly.GetManifestResourceStream("Kaption.Learn.words.en-pl.json");
        return JsonSerializer.Deserialize<Dictionary<string, string[]>>(stream);
    }

    // Index both sides by the first token. Never align by ordinal position, stem or substring.
    private static Dictionary<string, string[]> Index(IEnumerable<string> forms) =>
        forms.Distinct().GroupBy(form => Words().Match(form).Value)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}_'’‐‑-]+")]
    private static partial Regex Words();

    [GeneratedRegex(@"[<>{}\p{C}]|___")]
    private static partial Regex Markup();

    [GeneratedRegex(@"\p{L}[^.!?…;:]*")]
    private static partial Regex Sentences();

    // Reject pairs across sentence boundaries even if each term occurs only once.
    private static (int Number, int Total) SentenceAt(string line, int index)
    {
        int number = 0, total = 0;
        foreach (var sentence in Sentences().EnumerateMatches(line))
        {
            total++;
            if (index >= sentence.Index) number = total;
        }
        return (number, total);
    }

    // Store positions of complete forms only. A negative position means this form repeated.
    private static Dictionary<string, int> Find(string line, Dictionary<string, string[]> index)
    {
        var lookup = index.GetAlternateLookup<ReadOnlySpan<char>>();
        Dictionary<string, int> hits = null;
        ReadOnlySpan<char> text = line.AsSpan();
        foreach (var token in Words().EnumerateMatches(text))
        {
            if (!lookup.TryGetValue(text.Slice(token.Index, token.Length), out var candidates)) continue;
            foreach (var form in candidates)
            {
                if (!text[token.Index..].StartsWith(form, StringComparison.OrdinalIgnoreCase)) continue;
                int end = token.Index + form.Length;
                if (end < text.Length && Words().IsMatch(text.Slice(end, 1))) continue;
                hits ??= new(StringComparer.Ordinal);
                if (!hits.TryAdd(form, token.Index)) hits[form] = -1;
            }
        }
        return hits;
    }

    private static string UniqueForm(string term, Dictionary<string, int> target)
    {
        string match = null;
        foreach (string form in Forms[term])
        {
            if (!target.TryGetValue(form, out int at)) continue;
            if (at < 0) return null;
            // "Już teraz" contains "teraz". It is still one occurrence of "right now".
            if (match != null)
            {
                int previous = target[match];
                if (previous <= at && previous + match.Length >= at + form.Length) continue;
                if (at > previous || at + form.Length < previous + match.Length) return null;
            }
            match = form;
        }
        return match;
    }

    // Hold the choice for this line. A typed prefix can still become another sentence.
    internal string Pair(in ComposedSubtitle line, bool partial)
    {
        if (!line.Records || partial || line.Key.Length > 512 || line.Layered.Length > 512) return "";
        var id = (line.Key.Length, line.Key.GetHashCode(), line.Layered.Length, line.Layered.GetHashCode());
        if (_pair != null && id == _line) return _pair;
        _line = id;
        return _pair = Match(line);
    }

    private string Match(in ComposedSubtitle line)
    {
        _term = null;
        if (Markup().IsMatch(line.Key) || Markup().IsMatch(line.Layered)) return "";

        var source = Find(line.Key.Replace('’', '\''), English);
        if (source == null) return "";
        var target = Find(line.Layered, Polish);
        if (target == null) return "";

        // Prefer selected words, then phrases, then the least shown word.
        // Break ties in reading order.
        string translation = null;
        var best = (Ticked: false, Phrase: false, Fresh: int.MinValue);
        foreach (var (term, at) in source)
        {
            if (at < 0) continue;
            string match = UniqueForm(term, target);
            if (match == null) continue;
            // Another word can own this form even when the player did not select that word.
            if (source.Keys.Any(other => other != term && Forms[other].Contains(match))) continue;
            if (SentenceAt(line.Key, at) != SentenceAt(line.Layered, target[match])) continue;
            var rank = (Selection.Contains(term), term.Contains(' '), -_shown.GetValueOrDefault(term));
            if (_term == null || rank.CompareTo(best) > 0)
                (_term, translation, best) = (term, match, rank);
        }
        if (_term == null) return "";
        _shown[_term] = _shown.GetValueOrDefault(_term) + 1;
        return Pair(_term, translation);
    }

    private static string Pair(string term, string translation) =>
        (term.StartsWith("i ", StringComparison.Ordinal) ? "I" + term[1..] : term) + " → " + translation;
}
