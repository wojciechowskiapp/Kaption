using System;
using System.Collections.Generic;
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

    // Use the graph node or English line as the display key. A missing translation displays a dash.
    public readonly record struct AnswerMatch(AnswerTier Tier, string Key, string EnText, string Translation)
    {
    }

    // On the reader thread, allow fuzzy matches only among options expected at this point in the dialogue.
    // Otherwise require an exact match or show a dash, never the closest pack entry or English text.
    public sealed class AnswerMatcher
    {
        // Allow 15% errors only if the runner-up is at least three edits farther away.
        private const float FuzzyShare = 0.15f;
        private const float RunnerUpMargin = 3f;
        // Up to this many letters an option is "short": one misread letter at most, every other option 3 away.
        private const int ShortOption = 4;
        private const int StackCandidates = 32;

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

        // Reject both rows if they match one option.
        // OCR can drop the question mark in “Okay?” and leave two identical rows.
        public AnswerMatch[] MatchAll(AnswerRowSet rows, IReadOnlyList<AnswerCandidate> candidates)
        {
            var list = rows?.Rows ?? Array.Empty<AnswerRow>();
            var matches = new AnswerMatch[list.Count];
            for (int i = 0; i < list.Count; i++)
                matches[i] = list[i].IsUnread ? default : Match(list[i].Text, candidates);

            var claimed = new bool[matches.Length];
            for (int i = 0; i < matches.Length; i++)
            {
                if (matches[i].Key == null) continue;
                for (int j = i + 1; j < matches.Length; j++)
                    if (string.Equals(matches[i].Key, matches[j].Key, StringComparison.Ordinal))
                        claimed[i] = claimed[j] = true;
            }
            for (int i = 0; i < matches.Length; i++)
                if (claimed[i]) matches[i] = default;
            return matches;
        }

        public AnswerMatch Match(string rowText, IReadOnlyList<AnswerCandidate> candidates)
        {
            string text = AnswerRows.CleanText(rowText);
            string norm = OptimizedMatcher.NormalizeInput(text, true);
            if (norm.Length == 0) return default;

            if (_optionRoles.Count == 0)
            {
                return _pack != null && _pack.TryGetNormalizedUnique(text, out string key, out string value)
                    ? new AnswerMatch(AnswerTier.PackExact, key, key, value)
                    : default;
            }

            if (candidates is { Count: > 0 } && TryGraph(text, norm, candidates, out var graph))
                return new AnswerMatch(AnswerTier.Graph, "n:" + graph.NodeId, graph.EnText, graph.Translation);

            // The graph lost its place, or a menu follows a menu: only an exact option line will do.
            var lines = _context?.GetOptionLinesByText(text, _optionRoles, _translations);
            if (lines is { Count: > 0 } && TryPickAlike(text, norm, lines, out var line))
                return new AnswerMatch(AnswerTier.OptionExact, line.EnText, line.EnText, line.Translation);
            return default;
        }

        private static bool TryGraph(string text, string norm, IReadOnlyList<AnswerCandidate> candidates, out AnswerCandidate pick)
        {
            pick = default;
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
                ? distances[best] <= 1f && runnerUp >= RunnerUpMargin
                : distances[best] <= MathF.Max(1f, FuzzyShare * length) && runnerUp - distances[best] >= RunnerUpMargin;
            if (accept) pick = candidates[best];
            return accept;
        }

        // Prefer exact text. If normalized matches disagree on the translation, show a dash.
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
            for (int i = chosen + 1; i < lines.Count; i++)
            {
                if (!string.Equals(lines[i].Normalized, norm, StringComparison.Ordinal)) continue;
                if (bySurface && !OptimizedMatcher.SameSurfaceText(lines[i].EnText, text)) continue;
                if (!string.Equals(lines[i].Translation, lines[chosen].Translation, StringComparison.Ordinal)) return false;
            }
            pick = lines[chosen];
            return true;
        }
    }
}
