using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using GI_Subtitles.Services.Translation;

namespace GI_Subtitles.Services.Characters
{
    /// <summary>
    /// Recognises which character a quick-translate selection shows, from skill titles
    /// (weight 2) and the character name (weight 1). Titles shared by several characters are
    /// ignored; the winner needs at least 2 points and twice the runner-up's score.
    /// </summary>
    public sealed class CharacterDetector
    {
        private const int SkillWeight = 2;
        private const int NameWeight = 1;
        private const int MinKeyLength = 4;
        private const int MinFuzzyLength = 8;
        // A level may be a separate OCR line or share the character's line. Unlabelled
        // fractions, upgrade costs and level requirements are deliberately not stripped.
        private static readonly Regex LevelSuffix = new(
            @"(?:^|\s+)(?:lv\.?|level|poz\.?|poziom)\s*(?:[1-9][0-9]?|100)(?:\s*/\s*(?:[1-9][0-9]?|100))?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

        private readonly Dictionary<string, CharacterRecord> _skills = new Dictionary<string, CharacterRecord>(StringComparer.Ordinal);
        private readonly Dictionary<string, CharacterSkill> _titles = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CharacterRecord> _names = new Dictionary<string, CharacterRecord>(StringComparer.Ordinal);
        private readonly Dictionary<string, (CharacterRecord Owner, CharacterSkill Skill)> _labels = new(StringComparer.OrdinalIgnoreCase);

        public CharacterDetector(CharacterCatalog catalog)
        {
            if (catalog == null) return;
            var skillOwners = new Dictionary<string, HashSet<CharacterRecord>>(StringComparer.Ordinal);
            var nameOwners = new Dictionary<string, HashSet<CharacterRecord>>(StringComparer.Ordinal);
            foreach (var c in catalog.Characters)
            {
                AddLabel(c.Name, c);
                foreach (var s in c.Skills)
                {
                    AddLabel(s.Name, c, s);
                    int colon = s.Name?.IndexOf(':') ?? -1;
                    if (colon is > 0 and <= 32) AddLabel(s.Name[(colon + 1)..], c, s);
                    foreach (string key in Keys(s.Name))
                    {
                        Add(skillOwners, key, c);
                        if (!_titles.TryAdd(key, s)) _titles[key] = null;
                    }
                }
                foreach (string key in Keys(c.Name))
                    Add(nameOwners, key, c);
            }
            foreach (var kv in skillOwners.Where(kv => kv.Value.Count == 1)) _skills[kv.Key] = kv.Value.First();
            foreach (var kv in nameOwners.Where(kv => kv.Value.Count == 1)) _names[kv.Key] = kv.Value.First();
        }

        private void AddLabel(string text, CharacterRecord record, CharacterSkill skill = null)
        {
            string label = text?.Trim();
            if (string.IsNullOrEmpty(label) || label.Length < (skill == null ? 3 : MinKeyLength)) return;
            if (!_labels.TryAdd(label, (record, skill))) _labels[label] = default;
        }

        // Never auto-open from a fuzzy hit, a speaker prefix, or competing characters on a party screen.
        internal (CharacterRecord Record, bool Automatic, CharacterSkill Skill) ForPopup(IReadOnlyList<string> lines)
        {
            var fallback = Detect(lines?.Select(s => LevelSuffix.Replace(s?.Trim() ?? "", "")).ToArray(), out bool competing);
            if (competing) return (fallback, false, null);
            CharacterRecord candidate = null;
            CharacterSkill skill = null;
            bool otherText = false;
            foreach (var line in lines ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                string text = line.Trim();
                if (!_labels.TryGetValue(text, out var label))
                {
                    string name = LevelSuffix.Replace(text, "");
                    if (name.Length == 0) continue;
                    if (name == text || !_labels.TryGetValue(name, out label))
                    {
                        otherText = true;
                        continue;
                    }
                }
                if (label.Owner == null || (candidate != null && label.Owner != candidate) ||
                    (skill != null && label.Skill != null && label.Skill != skill)) return (fallback, false, null);
                candidate = label.Owner;
                skill ??= label.Skill;
            }
            if (candidate == null || (fallback != null && candidate != fallback)) return (fallback, false, null);
            // A name above dialogue can be a speaker, not the subject of the selection.
            if (skill == null && otherText) return (fallback, false, null);
            return (candidate, true, skill);
        }

        public CharacterRecord Detect(IReadOnlyList<string> lines) => Detect(lines, out _);

        private CharacterRecord Detect(IReadOnlyList<string> lines, out bool competing)
        {
            competing = false;
            if (lines == null || lines.Count == 0 || (_skills.Count == 0 && _names.Count == 0)) return null;

            var scores = new Dictionary<CharacterRecord, int>();
            CharacterSkill title = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string line in lines)
            {
                var keys = Keys(line).ToList();
                if (keys.Count == 0 || !seen.Add(keys[0])) continue;

                string matched = keys.FirstOrDefault(_skills.ContainsKey) ?? FuzzyTitle(keys);
                if (matched != null)
                {
                    // Two aliases of one skill are fine. Two different skills from the same
                    // kit are not a safe target for an automatic jump, even if OCR misread one.
                    var skill = _titles[matched];
                    competing |= skill == null || (title != null && skill != title);
                    title ??= skill;
                    Bump(scores, _skills[matched], SkillWeight);
                }
                else if (TryExact(_names, keys, out var hit))
                    Bump(scores, hit, NameWeight);
            }

            if (scores.Count == 0) return null;
            competing |= scores.Count > 1;
            var ranked = scores.OrderByDescending(kv => kv.Value).ToList();
            int best = ranked[0].Value;
            int runnerUp = ranked.Count > 1 ? ranked[1].Value : 0;
            return best >= SkillWeight && best >= 2 * runnerUp ? ranked[0].Key : null;
        }

        /// <summary>
        /// The index of the record's skill a recognised line names (whole title, or after a short "Kind:" prefix,
        /// normalised like the matcher), or -1. Lets the popup say which skill it recognised.
        /// </summary>
        public static int SkillIndexFor(CharacterRecord record, string line)
        {
            if (record == null) return -1;
            var keys = Keys(line).ToList();
            if (keys.Count == 0) return -1;
            for (int i = 0; i < record.Skills.Count; i++)
                foreach (string k in Keys(record.Skills[i].Name))
                    if (keys.Contains(k, StringComparer.Ordinal)) return i;
            return -1;
        }

        /// <summary>Normalized full text, plus the part after a short "Kind:" prefix.</summary>
        private static IEnumerable<string> Keys(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) yield break;
            string full = OptimizedMatcher.NormalizeInput(text, true);
            if (full.Length >= MinKeyLength) yield return full;

            int colon = text.IndexOf(':');
            if (colon > 0 && colon <= 32 && colon < text.Length - 1)
            {
                string tail = OptimizedMatcher.NormalizeInput(text.Substring(colon + 1), true);
                if (tail.Length >= MinKeyLength && tail != full) yield return tail;
            }
        }

        private static bool TryExact(Dictionary<string, CharacterRecord> index, List<string> keys, out CharacterRecord hit)
        {
            foreach (string k in keys)
                if (index.TryGetValue(k, out hit)) return true;
            hit = null;
            return false;
        }

        // OCR misreads ("Arr0w"): allow ~10% weighted edits on longer titles only.
        private string FuzzyTitle(List<string> keys)
        {
            string hit = null;
            float bestD = float.MaxValue;
            foreach (string k in keys)
            {
                if (k.Length < MinFuzzyLength) continue;
                float limit = Math.Max(1f, k.Length * 0.1f);
                foreach (var kv in _skills)
                {
                    if (Math.Abs(kv.Key.Length - k.Length) > 2) continue;
                    float d = OcrWeightedDistance.Calculate(k.AsSpan(), kv.Key.AsSpan(), limit);
                    if (d <= limit && d < bestD)
                    {
                        bestD = d;
                        hit = kv.Key;
                    }
                }
            }
            return hit;
        }

        private static void Add(Dictionary<string, HashSet<CharacterRecord>> owners, string key, CharacterRecord c)
        {
            if (!owners.TryGetValue(key, out var set)) owners[key] = set = new HashSet<CharacterRecord>();
            set.Add(c);
        }

        private static void Bump(Dictionary<CharacterRecord, int> scores, CharacterRecord c, int by) =>
            scores[c] = scores.TryGetValue(c, out int v) ? v + by : by;
    }
}
