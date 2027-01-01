using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using GI_Subtitles.Services.Translation;

namespace GI_Subtitles.Services.Answers
{
    public enum AnswerTier
    {
        None,
        Graph,
        // All matching option lines must agree on one Polish translation.
        OptionExact,
        PackExact,
    }

    // Use the graph node or English line as the display key. A missing translation leaves the English.
    public readonly record struct AnswerMatch(AnswerTier Tier, string Key, string EnText, string Translation)
    {
    }

    // On the reader thread, allow fuzzy matches only among options expected at this point in the dialogue.
    // Otherwise require a whole line of the game, almost letter for letter, or leave the game's own text.
    public sealed class AnswerMatcher
    {
        // Allow 15% errors only if the runner-up is at least three edits farther away.
        private const float FuzzyShare = 0.15f;
        private const float RunnerUpMargin = 3f;
        // Up to this many letters an option is "short": one misread letter at most, every other option 3 away.
        private const int ShortOption = 6;
        private const int StackCandidates = 32;
        private const int LettersPerMisread = 14, LettersPerMisreadBeside = 8;
        private static readonly HashSet<string> Persons = new(StringComparer.OrdinalIgnoreCase) { "he", "she", "him", "her", "his", "hers", "himself", "herself" };

        private readonly IGameDialogueContext _context;
        private readonly IReadOnlyList<string> _optionRoles;
        private readonly Dictionary<string, string> _translations;
        private readonly OptimizedMatcher _pack;

        // Without option roles in the manifest, only exact pack keys are safe.
        public AnswerMatcher(IGameDialogueContext context, IReadOnlyList<string> optionRoles,
            Dictionary<string, string> translations, OptimizedMatcher pack)
        {
            _context = context;
            _optionRoles = optionRoles ?? Array.Empty<string>();
            _translations = translations;
            _pack = pack;
        }

        private const int LinesToPart = 6;

        /// <summary>Two answers close together pass for one in two rows. When the whole is no known line and all of its parts are, they are answers of their own.</summary>
        public AnswerRowSet Apart(AnswerRowSet rows, IReadOnlyList<AnswerCandidate> candidates)
        {
            var seen = new Dictionary<string, bool>();
            bool Known(string text) => seen.TryGetValue(text, out bool known) ? known : seen[text] = Match(text, candidates).Key != null || MatchBeside(text).Key != null;
            // "No." above a long answer costs that one two letters: only a whole read without a mistake outweighs its parts.
            bool Whole(string text) => Match(text, candidates).EnText is { } line && OptimizedMatcher.NormalizeInput(line, true) == OptimizedMatcher.NormalizeInput(AnswerRows.CleanText(text), true);
            if (!rows.Rows.Any(r => r.Lines is { Count: > 1 and <= LinesToPart })) return rows;
            var apart = new List<AnswerRow>();
            foreach (var row in rows.Rows)
            {
                if (row.Lines is not { Count: > 1 and <= LinesToPart } lines || Whole(row.Text)) { apart.Add(row); continue; }
                // From the last row up: what follows a part has to be known too. The shortest part first, or "No." goes into the long answer below it.
                var from = new List<AnswerRow>[lines.Count + 1];
                from[^1] = [];
                for (int i = lines.Count - 1; i >= 0; i--)
                    for (int end = i + 1; end <= lines.Count && from[i] == null; end++)
                    {
                        if (from[end] == null || i == 0 && end == lines.Count) continue;
                        var part = lines.Skip(i).Take(end - i).Aggregate((a, b) => new AnswerRow(Rectangle.Union(a.Bounds, b.Bounds), a.Text + " " + b.Text));
                        if (Known(part.Text)) from[i] = [part, .. from[end]];
                    }
                apart.AddRange(from[0] ?? [row]);
            }
            return rows with { Rows = apart };
        }

        // Reject both rows if they match one option.
        // OCR can drop the question mark in “Okay?” and leave two identical rows.
        // One sure answer makes the other rows of its column answers too, within column pixels. A doubted row stays doubted.
        public AnswerMatch[] MatchAll(AnswerRowSet rows, IReadOnlyList<AnswerCandidate> candidates, double column = 0)
        {
            var list = rows?.Rows ?? Array.Empty<AnswerRow>();
            var matches = new AnswerMatch[list.Count];
            var doubted = new bool[list.Count];
            for (int i = 0; i < list.Count; i++)
                matches[i] = list[i].IsUnread ? default : Match(list[i].Text, candidates, out doubted[i]);
            RejectAlike(matches, doubted);
            if (column <= 0) return matches;

            var sure = Enumerable.Range(0, matches.Length).Where(i => matches[i].Translation != null).Select(i => list[i].Bounds.Left).ToArray();
            for (int i = 0; i < matches.Length; i++)
                if (matches[i].Key == null && !doubted[i] && !list[i].IsUnread && sure.Any(left => Math.Abs(left - list[i].Bounds.Left) <= column))
                    matches[i] = MatchBeside(list[i].Text);
            RejectAlike(matches, doubted);
            return matches;
        }

        private static void RejectAlike(AnswerMatch[] matches, bool[] claimed)
        {
            for (int i = 0; i < matches.Length; i++)
            {
                if (matches[i].Key == null) continue;
                for (int j = i + 1; j < matches.Length; j++)
                    if (string.Equals(matches[i].Key, matches[j].Key, StringComparison.Ordinal))
                        claimed[i] = claimed[j] = true;
            }
            for (int i = 0; i < matches.Length; i++)
                if (claimed[i]) matches[i] = default;
        }

        public AnswerMatch Match(string rowText, IReadOnlyList<AnswerCandidate> candidates) => Match(rowText, candidates, out _);

        private AnswerMatch Match(string rowText, IReadOnlyList<AnswerCandidate> candidates, out bool doubted)
        {
            doubted = false;
            string text = AnswerRows.CleanText(rowText);
            string norm = OptimizedMatcher.NormalizeInput(text, true);
            if (norm.Length == 0) return default;

            if (_optionRoles.Count == 0)
            {
                if (_pack == null) return default;
                return MatchPack(text, norm, LettersPerMisread, out doubted);
            }

            if (candidates is { Count: > 0 })
            {
                if (TryGraph(text, norm, candidates, out var graph, out bool between) && SamePersons(text, graph.EnText))
                    return new AnswerMatch(AnswerTier.Graph, "n:" + graph.NodeId, graph.EnText, graph.Translation);

                // Two answers of this very menu read alike: the wrong one of them would be worse than English.
                doubted = between || candidates.Any(c => c.Normalized == norm);
                if (doubted && !between) return default;
            }

            // The graph lost its place, or a menu follows a menu: only an exact option line will do.
            var lines = _context?.GetOptionLinesByText(text, _optionRoles, _translations);
            if (lines is { Count: > 0 } && TryPickAlike(text, norm, lines, out var line))
            {
                doubted = LooksLikeName(text, line.EnText);
                return new AnswerMatch(AnswerTier.OptionExact, line.EnText, line.EnText, doubted ? null : line.Translation);
            }
            if (doubted || _pack == null) return default;
            // The game's dialogue data misses many conversations, "This can't be good..." among them, though the pack has their Polish.
            // A whole sentence of the pack is safe. A word without a full stop may be a button, and an answer the data knows under
            // several Polish lines stays English.
            bool known = lines is { Count: > 0 };
            var other = known ? MatchLong(text, norm, LettersPerMisread) : MatchPack(text, norm, LettersPerMisread, out doubted);
            return other.EnText is { } en && (!known && !char.IsLetterOrDigit(en.TrimEnd()[^1]) || _context?.GetOptionLinesByText(en, _optionRoles, _translations) is { Count: > 0 }) ? other : default;
        }

        /// <summary>For a row in one column with a sure answer: any line of the game will do, and it may be misread more.</summary>
        public AnswerMatch MatchBeside(string rowText)
        {
            string text = AnswerRows.CleanText(rowText);
            string norm = OptimizedMatcher.NormalizeInput(text, true);
            return norm.Length < 2 || _pack == null ? default : MatchPack(text, norm, LettersPerMisreadBeside, out _);
        }

        private AnswerMatch MatchPack(string text, string norm, int lettersPerMisread, out bool isName)
        {
            isName = false;
            if (_pack.TryGetExactValue(text, out string same)) return new AnswerMatch(AnswerTier.PackExact, text, text, same);
            if (_pack.TryGetNormalizedUnique(text, out string key, out string value))
            {
                isName = LooksLikeName(text, key);
                // It keeps the key: another row that reads the same is then in doubt too.
                return new AnswerMatch(AnswerTier.PackExact, key, key, isName ? null : value);
            }
            return MatchLong(text, norm, lettersPerMisread);
        }

        // "Eye of Graeae" is the speaker, "Eye of Graeae...?" an answer.
        private static bool LooksLikeName(string read, string line) => read.Length < 24 && char.IsLetterOrDigit(read[^1]) && !char.IsLetterOrDigit(line.TrimEnd()[^1]);

        // Games print one line with "he" or "she" by the player's choice, and the Polish differs. A misread never decides it.
        private static bool SamePersons(string read, string line)
        {
            static IEnumerable<string> Of(string s) => s.Split([' ', ',', '.', '!', '?', '\'', '’', '…', '"', '(', ')', '-'], StringSplitOptions.RemoveEmptyEntries).Where(Persons.Contains);
            return Of(read).SequenceEqual(Of(line), StringComparer.OrdinalIgnoreCase);
        }

        // A long answer nearly always has a letter misread. One in fourteen still tells "Go north, then wait" from "Go south, then wait".
        private AnswerMatch MatchLong(string text, string norm, int lettersPerMisread)
        {
            float limit = norm.Length / lettersPerMisread;
            if (limit < 1) return default;
            string value = _pack.FindClosestMatch(text, out string key);
            if (string.IsNullOrEmpty(value)) return default;
            string line = OptimizedMatcher.NormalizeInput(key, true);
            return OcrWeightedDistance.Calculate(norm, line, limit + 1) <= limit && SamePersons(text, key) && !LooksLikeName(text, key) ? new AnswerMatch(AnswerTier.PackExact, key, key, value) : default;
        }

        private static bool TryGraph(string text, string norm, IReadOnlyList<AnswerCandidate> candidates, out AnswerCandidate pick, out bool between)
        {
            pick = default;
            between = false;
            int count = candidates.Count;
            bool anyEqual = false;
            int longest = 0;
            for (int i = 0; i < count; i++)
            {
                string c = candidates[i].Normalized;
                if (string.IsNullOrEmpty(c)) continue;
                if (string.Equals(c, norm, StringComparison.Ordinal)) anyEqual = true;
                if (c.Length > longest) longest = c.Length;
            }
            // Exact punctuation distinguishes otherwise identical choices.
            if (anyEqual) return TryPickAlike(text, norm, candidates, out pick);
            if (longest == 0) return false;

            float limit = MathF.Max(1f, FuzzyShare * longest) + RunnerUpMargin;
            Span<float> distances = count <= StackCandidates ? stackalloc float[StackCandidates] : new float[count];
            int best = -1;
            for (int i = 0; i < count; i++)
            {
                string c = candidates[i].Normalized;
                distances[i] = string.IsNullOrEmpty(c) ? float.MaxValue : OcrWeightedDistance.Calculate(norm, c, limit);
                if (best < 0 || distances[i] < distances[best]) best = i;
            }

            float runnerUp = float.MaxValue;
            for (int i = 0; i < count; i++)
                if (i != best && distances[i] < runnerUp) runnerUp = distances[i];

            int length = candidates[best].Normalized.Length;
            bool accept = length <= ShortOption
                ? distances[best] < 1f && runnerUp >= RunnerUpMargin
                : distances[best] <= MathF.Max(1f, FuzzyShare * length) && runnerUp - distances[best] >= RunnerUpMargin;
            if (accept) pick = candidates[best];
            // As near to another answer of the menu. The same line printed twice is no doubt.
            for (int i = 0; i < count && !accept && !between; i++)
                between = distances[i] - distances[best] < RunnerUpMargin && distances[i] <= MathF.Max(1f, FuzzyShare * length) + RunnerUpMargin &&
                    !string.Equals(candidates[i].Normalized, candidates[best].Normalized, StringComparison.Ordinal);
            return accept;
        }

        // Prefer exact text. Lines printed alike and translated in several ways ("Goodbye.") take the one most of them agree on.
        private static bool TryPickAlike(string text, string norm, IReadOnlyList<AnswerCandidate> lines, out AnswerCandidate pick)
        {
            pick = default;
            int first = -1, surface = -1;
            for (int i = 0; i < lines.Count; i++)
            {
                if (!string.Equals(lines[i].Normalized, norm, StringComparison.Ordinal)) continue;
                if (first < 0) first = i;
                if (surface < 0 && OptimizedMatcher.SameSurfaceText(lines[i].EnText, text)) surface = i;
            }
            if (first < 0) return false;

            bool bySurface = surface >= 0;
            int chosen = bySurface ? surface : first;
            var alike = lines.Where(l => string.Equals(l.Normalized, norm, StringComparison.Ordinal) &&
                (!bySurface || OptimizedMatcher.SameSurfaceText(l.EnText, text)));
            var common = alike.GroupBy(l => l.Translation).MaxBy(g => g.Count());
            if (common.Count() * 2 <= alike.Count()) return false;
            pick = lines[chosen] with { Translation = common.Key };
            return true;
        }
    }
}
