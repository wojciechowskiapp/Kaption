using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Models;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Security;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>
    /// English SymSpell lookups within two edits take about 5 µs.
    /// The n-gram and weighted distance path takes about 1 ms.
    /// </summary>
    public class OptimizedMatcher
    {
        private readonly Entry[] _entries;
        private readonly LineLetters _letters;
        private readonly GramIndex _grams;
        private readonly byte[] _shortLines; // a LineList of the lines with fewer letters than a run

        private readonly SymSpellIndex _symSpellIndex;
        private readonly bool _useOcrWeightedDistance;

        public bool Loaded = false;
        public bool isEng = false;
        private readonly string _localSource;
        private readonly Dictionary<string, string> _exactLocal;
        internal bool LocalExactOnly => _exactLocal != null;

        private readonly int _ngramSize;

        private struct Entry
        {
            public string OriginalKey;
            public string Value;
        }

        public int EntryCount => _entries?.Length ?? 0;

        // Local sources use whole-line keys only.
        // Reusing an English fuzzy index can match the wrong language.
        internal OptimizedMatcher(LocalSubtitlePair pair, Dictionary<string, string> dictionary)
        {
            if (!pair.ExactOnly) throw new ArgumentException("Expected a local exact-match source.", nameof(pair));
            _localSource = pair.Source;
            _exactLocal = dictionary;
            _entries = new Entry[dictionary.Count];
            int i = 0;
            foreach (var (key, text) in dictionary)
                _entries[i++] = new Entry { OriginalKey = key, Value = text };
            Loaded = true;
        }

        /// <summary>
        /// Building both indexes for 561,000 Genshin lines takes 1–2 seconds, so no disk cache is needed.
        /// Leave most threads for the game during a live rebuild.
        /// </summary>
        public OptimizedMatcher(Dictionary<string, string> lines, string inputLanguage,
            IProgress<(int percent, string message)> progress = null, int threads = 0)
        {
            isEng = inputLanguage == "EN";
            _useOcrWeightedDistance = Config.Get<bool>("OcrWeightedDistance", true);
            _ngramSize = isEng ? GramIndex.EnglishLength : GramIndex.OtherLength;
            // Each worker needs its own counting arrays, limiting the benefit of extra threads.
            threads = Math.Clamp(threads > 0 ? threads : Environment.ProcessorCount, 1, 8);
            if (lines == null || lines.Count < 20_000) threads = 1;

            progress?.Report((50, "Building the search index..."));
            _entries = new Entry[lines?.Count ?? 0];
            int count = 0;
            foreach (var (key, value) in lines ?? []) _entries[count++] = new Entry { OriginalKey = key, Value = value };
            _letters = new LineLetters(Array.ConvertAll(_entries, line => line.OriginalKey), isEng, threads);
            _shortLines = LineList.Of(Enumerable.Range(0, count).Where(i => _letters.LengthOf(i) < _ngramSize));

            progress?.Report((65, "Building the search index..."));
            _grams = new GramIndex(_letters, threads);
            progress?.Report((85, "Building the search index..."));
            if (isEng && Config.Get<bool>("UseSymSpell", true)) _symSpellIndex = new SymSpellIndex(_letters, threads);
            Loaded = true;
            progress?.Report((98, "Search index ready"));
        }

        private int GetKeyLength(int slot) => _letters.LengthOf(slot);
        private string GetOriginalKey(int slot) => _entries[slot].OriginalKey;
        private string GetValue(int slot) => _entries[slot].Value;

        public string OriginalKeyAt(int slot) => slot >= 0 && slot < EntryCount ? GetOriginalKey(slot) : null;

        public string ValueAt(int slot) => slot >= 0 && slot < EntryCount ? GetValue(slot) : null;

        // Keep scratch space per thread because the WPF dispatcher and
        // background readers can match concurrently.
        // Lines that may hold the text, with the number of its grams each of them shares.
        [ThreadStatic] private static Dictionary<int, int> t_candidateSet;
        [ThreadStatic] private static List<(int Place, int Count)> t_fallbackBuckets;

        private const int CandidateSetRetentionLimit = 16384;
        private const int FallbackBudgetGramFactor = 4;

        private static readonly Comparison<(int Place, int Count)> BucketBySizeAscending = (a, b) => a.Count.CompareTo(b.Count);

        // Discard unusually large sets so a single input cannot
        // pin memory for the thread's lifetime.
        private static Dictionary<int, int> RentCandidateSet()
        {
            var set = t_candidateSet;
            if (set == null || set.Count > CandidateSetRetentionLimit)
            {
                set = new Dictionary<int, int>(1024);
                t_candidateSet = set;
                return set;
            }

            set.Clear();
            return set;
        }

        private static void Share(Dictionary<int, int> candidates, int id) =>
            System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(candidates, id, out _)++;

        // Dialogue and answers read as one text share a gram with tens of thousands of lines, and comparing it with each
        // of them held the UI thread for a second. The line on the screen shares far more grams than a chance one.
        internal const int Compared = 500;

        private static int EnoughShared(Dictionary<int, int> candidates, int inputLen)
        {
            // A misread in a short text can leave a single shared gram, and short texts are quick to compare.
            if (inputLen < 40 || candidates.Count <= Compared) return 0;
            Span<int> lines = stackalloc int[64];
            lines.Clear();
            foreach (int shared in candidates.Values) lines[Math.Min(shared, lines.Length - 1)]++;
            int enough = lines.Length - 1;
            while (enough > 0 && lines[enough] == 0) enough--;
            for (int kept = lines[enough]; enough > 0 && kept + lines[enough - 1] <= Compared; enough--) kept += lines[enough - 1];
            return enough;
        }

        private static bool Has(List<(int Place, int Count)> buckets, int place)
        {
            foreach (var bucket in buckets)
                if (bucket.Place == place) return true;
            return false;
        }

        // When every bucket exceeds the cap, use the whole union if it
        // fits and otherwise start with the rarest.
        private void AddFallbackCandidates(
            ReadOnlySpan<char> inputSpan, int inputLen, int step, int budget, Dictionary<int, int> candidates)
        {
            var buckets = t_fallbackBuckets ??= new(64);
            buckets.Clear();

            long total = 0;
            for (int i = 0; i <= inputLen - _ngramSize; i += step)
            {
                int place = _grams.PlaceOf(inputSpan.Slice(i, _ngramSize));
                if (place < 0 || Has(buckets, place)) continue;
                int lines = _grams.CountAt(place);
                buckets.Add((place, lines));
                total += lines;
            }

            if (buckets.Count == 0) return;

            if (total <= budget)
            {
                for (int b = 0; b < buckets.Count; b++)
                {
                    foreach (int id in _grams.LinesAt(buckets[b].Place)) Share(candidates, id);
                }
                return;
            }

            // Every complete match contains even the rarest input gram, so
            // starting there saves distance comparisons.
            buckets.Sort(BucketBySizeAscending);

            int used = 0;
            for (int b = 0; b < buckets.Count; b++)
            {
                int len = buckets[b].Count;
                if (b > 0 && used + len > budget) break;
                foreach (int id in _grams.LinesAt(buckets[b].Place)) Share(candidates, id);
                used += len;
            }
        }

        public string FindClosestMatch(string input, out string Key)
            => FindClosestMatch(input, out Key, out _);

        /// <summary>
        /// Exact lookup preserves punctuation.
        /// Normalizing Eula and Eula? to the same key would be ambiguous.
        /// </summary>
        public bool TryGetExactValue(string key, out string value)
        {
            if (LocalExactOnly) return _exactLocal.TryGetValue(LocalSourceText.Key(key, _localSource), out value);
            value = null;
            string want = key?.Trim();
            if (string.IsNullOrEmpty(want)) return false;
            string norm = NormalizeInput(want, isEng);
            if (norm.Length == 0) return false;

            foreach (int id in ExactPool(norm))
            {
                if (_letters.Is(id, norm) &&
                    string.Equals(GetOriginalKey(id)?.Trim(), want, StringComparison.Ordinal))
                {
                    value = GetValue(id);
                    return !string.IsNullOrEmpty(value);
                }
            }
            return false;
        }

        /// <summary>
        /// Prefer keys that look identical on screen. Reject disagreements among equally good keys.
        /// Run once per new subtitle or choice row, outside the per-tick path.
        /// </summary>
        public bool TryGetNormalizedUnique(string text, out string key, out string value)
        {
            if (LocalExactOnly)
            {
                key = LocalSourceText.Key(text, _localSource);
                if (_exactLocal.TryGetValue(key, out value)) return true;
                key = null;
                return false;
            }
            key = null;
            value = null;
            string want = text?.Trim();
            if (string.IsNullOrEmpty(want)) return false;
            string norm = NormalizeInput(want, isEng);
            if (norm.Length == 0) return false;

            LineList pool = ExactPool(norm);
            int first = -1, surface = -1;
            foreach (int id in pool)
            {
                if (!_letters.Is(id, norm)) continue;
                if (first < 0) first = id;
                if (surface < 0 && SameSurfaceText(GetOriginalKey(id), want)) surface = id;
            }
            if (first < 0) return false;

            bool bySurface = surface >= 0;
            int pick = bySurface ? surface : first;
            string picked = GetValue(pick);
            if (string.IsNullOrEmpty(picked)) return false;
            foreach (int id in pool)
            {
                if (id == pick || !_letters.Is(id, norm)) continue;
                if (bySurface && !SameSurfaceText(GetOriginalKey(id), want)) continue;
                if (!string.Equals(GetValue(id), picked, StringComparison.Ordinal)) return false;
            }
            key = GetOriginalKey(pick);
            value = picked;
            return true;
        }

        // Ignore whitespace and quote style only. Case and punctuation can change meaning.
        internal static bool SameSurfaceText(ReadOnlySpan<char> a, ReadOnlySpan<char> b, bool orStart = false)
        {
            int i = 0, j = 0;
            while (true)
            {
                while (i < a.Length && char.IsWhiteSpace(a[i])) i++;
                while (j < b.Length && char.IsWhiteSpace(b[j])) j++;
                if (i == a.Length || j == b.Length) return j == b.Length && (orStart || i == a.Length);
                if (FoldQuote(a[i]) != FoldQuote(b[j])) return false;
                i++;
                j++;
            }
        }

        private static char FoldQuote(char c) => c switch
        {
            '‘' or '’' or 'ʼ' => '\'',
            '“' or '”' => '"',
            _ => c,
        };

        // All keys with this normalization appear in the smallest bucket.
        private LineList ExactPool(string norm)
        {
            if (norm.Length < _ngramSize) return ShortLines;
            int smallest = -1;
            for (int i = 0; i <= norm.Length - _ngramSize; i++)
            {
                int place = _grams.PlaceOf(norm.AsSpan(i, _ngramSize));
                if (place < 0) return default;
                if (smallest < 0 || _grams.CountAt(place) < _grams.CountAt(smallest)) smallest = place;
            }
            return _grams.LinesAt(smallest);
        }

        private LineList ShortLines => new(_shortLines, 0, _shortLines.Length);

        /// <summary>
        /// Also reports when the input covers only part of the selected key.
        /// Such matches may be previewed, but do not confirm dialogue progress.
        /// </summary>
        public string FindClosestMatch(string input, out string Key, out bool isPartialMatch)
            => FindClosestMatch(input, out Key, out isPartialMatch, out _);

        /// <summary>
        /// More letters can resolve ambiguous continuations. Distinguish that case from a miss.
        /// </summary>
        public string FindClosestMatch(string input, out string Key, out bool isPartialMatch, out bool isAmbiguous)
        {
            isPartialMatch = false;
            isAmbiguous = false;
            if (LocalExactOnly)
                return TryGetNormalizedUnique(input, out Key, out string exact) ? exact : "";
            string normInput = NormalizeInput(input, isEng);

            if (string.IsNullOrEmpty(normInput))
            {
                Key = "";
                return "";
            }

            int inputLen = normInput.Length;

            // Only return complete lines here.
            // SymSpell misses continuations three or more letters longer.
            int symIdx = -1;
            if (_symSpellIndex != null &&
                _symSpellIndex.TryFindMatch(normInput, out int symHit, out int symDist) && symDist <= 2)
            {
                if (symDist == 0 && GetKeyLength(symHit) == inputLen)
                {
                    string exactValue = GetValue(symHit);
                    if (!string.IsNullOrEmpty(exactValue))
                    {
                        Key = GetOriginalKey(symHit);
                        return exactValue;
                    }
                }
                else
                {
                    symIdx = symHit;
                }
            }

            Dictionary<int, int> candidates = RentCandidateSet();

            if (inputLen < _ngramSize)
            {
                foreach (int id in ShortLines) candidates.TryAdd(id, 0);
            }
            else
            {
                int maxCandidatesPerGram = 2000;
                bool foundRareGram = false;
                int step = inputLen > 50 ? 2 : 1;

                var inputSpan = normInput.AsSpan();
                for (int i = 0; i <= inputLen - _ngramSize; i += step)
                {
                    int place = _grams.PlaceOf(inputSpan.Slice(i, _ngramSize));
                    if (place < 0 || _grams.CountAt(place) > maxCandidatesPerGram) continue;
                    foundRareGram = true;
                    foreach (int id in _grams.LinesAt(place)) Share(candidates, id);
                }

                if (!foundRareGram)
                {
                    AddFallbackCandidates(inputSpan, inputLen, step,
                        maxCandidatesPerGram * FallbackBudgetGramFactor, candidates);
                }

                if (inputLen < 10)
                {
                    foreach (int id in ShortLines) candidates.TryAdd(id, 0);
                }
            }

            // No distance above Reach can be accepted.
            int globalBestDistance = isEng ? (int)Reach(inputLen) + 1 : int.MaxValue;
            float globalBestWeightedDist = globalBestDistance;
            int bestIndex = -1;
            int firstRows = -1; // longest key covering whole rows above the choices
            int settled = 0;    // prefix required of later candidates

            // Only a unique continuation can resolve unfinished text.
            // Every continuation shares all input grams.
            int completion = -1;
            bool ambiguous = false;
            foreach (int id in candidates.Keys)
            {
                int keyLen = GetKeyLength(id);
                if (keyLen == inputLen)
                {
                    if (_letters.Is(id, normInput))
                    {
                        Key = GetOriginalKey(id);
                        return GetValue(id);
                    }
                }
                else if (!ambiguous && keyLen > inputLen && _letters.StartsWith(id, normInput))
                {
                    if (completion < 0) completion = id;
                    else if (!_letters.Same(id, completion)) ambiguous = true;
                }
            }

            // Below one n-gram only short keys are candidates, so uniqueness is unprovable.
            if (ambiguous || inputLen < _ngramSize)
            {
                isAmbiguous = ambiguous;
                Key = "";
                return "";
            }

            if (completion >= 0)
            {
                Key = GetOriginalKey(completion);
                isPartialMatch = true;
                return GetValue(completion);
            }

            if (symIdx >= 0)
            {
                string symValue = GetValue(symIdx);
                if (!string.IsNullOrEmpty(symValue) && (!isEng || IsSameLine(input, normInput, symIdx)))
                {
                    Key = GetOriginalKey(symIdx);
                    isPartialMatch = GetKeyLength(symIdx) > inputLen;
                    return symValue;
                }
            }

            int enough = EnoughShared(candidates, inputLen);
            foreach (var (id, shared) in candidates)
            {
                if (shared < enough && !normInput.StartsWith(_letters[id], StringComparison.Ordinal)) continue;
                if (settled > 0 && !_letters.StartsWith(id, normInput.AsSpan(0, settled))) continue;
                ReadOnlySpan<char> normKey = _letters[id];
                int keyLen = normKey.Length;

                int currentDistance;

                if (keyLen >= inputLen)
                {
                    // Accept clipped edges without treating a few words
                    // from the middle as a whole line.
                    if (inputLen > 10 && keyLen <= (isEng ? Math.Min(150, inputLen * 2) : 150) && normKey.IndexOf(normInput) >= 0)
                    {
                        currentDistance = 0;
                    }
                    else
                    {
                        ReadOnlySpan<char> keySpan = normKey.Slice(0, inputLen);

                        if (_useOcrWeightedDistance && isEng)
                        {
                            float weightedDist = OcrWeightedDistance.Calculate(
                                normInput.AsSpan(), keySpan, globalBestWeightedDist);
                            currentDistance = (int)Math.Ceiling(weightedDist);

                            if (weightedDist < globalBestWeightedDist)
                            {
                                globalBestWeightedDist = weightedDist;
                                globalBestDistance = currentDistance;
                                bestIndex = id;
                            }
                            continue;
                        }
                        else
                        {
                            currentDistance = CalculateLevenshteinDistance(normInput.AsSpan(), keySpan, globalBestDistance);
                        }
                    }
                }
                else
                {
                    bool near = inputLen - keyLen <= globalBestDistance;
                    if (!near && !isEng) continue;

                    if (normInput.StartsWith(normKey, StringComparison.Ordinal))
                    {
                        // A shorter key may end above a choice list.
                        // Never accept it halfway through a printed row.
                        bool wholeRows = EndsAtLineBreak(input, keyLen, isEng);
                        int below = 0;
                        if (wholeRows && isEng)
                        {
                            (bool sure, bool possible, below) = FirstRows(input, keyLen, inputLen);
                            // A word or two below is no line's end: "UID" is as close to "Did he..." as a misread is.
                            if (!sure || below > MinRowLetters)
                            {
                                if (!possible || (firstRows >= 0 && keyLen <= GetKeyLength(firstRows))) continue;
                                firstRows = id;
                                if (!sure) continue;
                                // Allow misread rows below only when a longer key shares the prefix
                                // and accounts for at least half their letters.
                                settled = keyLen;
                                if (bestIndex >= 0 && !_letters.StartsWith(bestIndex, id))
                                {
                                    bestIndex = -1;
                                    globalBestWeightedDist = globalBestDistance = (int)Reach(inputLen) + 1;
                                }
                                globalBestDistance = Math.Min(globalBestDistance, inputLen - keyLen - below / 2 + 1);
                                globalBestWeightedDist = Math.Min(globalBestWeightedDist, globalBestDistance);
                                continue;
                            }
                        }
                        else if (!near)
                        {
                            continue;
                        }
                        currentDistance = wholeRows ? 0 : inputLen - keyLen;
                    }
                    else if (!near)
                    {
                        continue;
                    }
                    else
                    {
                        if (_useOcrWeightedDistance && isEng)
                        {
                            float weightedDist = OcrWeightedDistance.Calculate(
                                normInput.AsSpan(), normKey, globalBestWeightedDist);
                            currentDistance = (int)Math.Ceiling(weightedDist);

                            if (weightedDist < globalBestWeightedDist)
                            {
                                globalBestWeightedDist = weightedDist;
                                globalBestDistance = currentDistance;
                                bestIndex = id;
                            }
                            continue;
                        }
                        else
                        {
                            currentDistance = CalculateLevenshteinDistance(normInput.AsSpan(), normKey, globalBestDistance);
                        }
                    }
                }

                if (currentDistance < globalBestDistance)
                {
                    globalBestDistance = currentDistance;
                    globalBestWeightedDist = currentDistance;
                    bestIndex = id;
                    if (currentDistance == 0) break;
                }
            }

            bool accepted = bestIndex != -1 && (globalBestDistance == 0 ||
                (isEng ? IsSameLine(input, normInput, bestIndex, settled) : globalBestDistance <= Math.Max(2, inputLen * 0.4)));
            if (!accepted) bestIndex = firstRows;
            if (bestIndex != -1)
            {
                Key = GetOriginalKey(bestIndex);
                isPartialMatch = GetKeyLength(bestIndex) > inputLen;
                return GetValue(bestIndex);
            }

            Key = "";
            return "";
        }

        // Across five games, nearly all matches beyond 20% errors were wrong. Allow 15% for reads at least three
        // letters short because many lines share openings. Always allow one error.
        private const float WholeLineShare = 0.2f, LineStartShare = 0.15f;

        // A choice, button or account number may surround the dialogue.
        // Require enough letters to identify the spoken rows.
        private const float LineRowsShare = 0.6f, LongerRow = 1.4f;
        private const int MinRowLetters = 8, MaxRows = 24;

        // Player names replace tokens such as {NICKNAME} or Rover and
        // carry no evidence, so use the wider limit.
        internal string[] NameStandIns { get; set; } = [GameDesktop.DefaultPackNameToken];

        private static float Reach(int inputLen) => Math.Max(5f, inputLen * 0.4f);

        // Patch-day and cutscene lines can be absent from the English pack. Verify the nearest key before displaying it.
        // If another key already covers the first rows, require this one to explain what follows.
        private bool IsSameLine(string input, string read, int id, int above = 0)
        {
            ReadOnlySpan<char> key = _letters[id];
            string original = GetOriginalKey(id);
            bool named = original != null && Array.Exists(NameStandIns, token => token.Length > 0 && original.Contains(token, StringComparison.Ordinal));

            Span<int> ends = stackalloc int[MaxRows + 1], words = stackalloc int[MaxRows + 1];
            int rows = SplitRows(input, ends, words);
            Span<float> best = read.Length < 512 ? stackalloc float[read.Length + 1] : new float[read.Length + 1];
            for (int first = 0; first < rows && words[rows] - words[first] >= LineRowsShare * words[rows]; first++)
            {
                ReadOnlySpan<char> rest = read.AsSpan(ends[first]);
                OcrWeightedDistance.CalculateToStart(rest, key, best);
                for (int last = rows; last > first && words[last] - words[first] >= LineRowsShare * words[rows]; last--)
                {
                    int length = ends[last] - ends[first];
                    if ((length <= MinRowLetters && length < read.Length) || ends[last] <= above) break;
                    float limit = named ? Reach(length)
                        : key.Length > length + 2 ? length * LineStartShare : Math.Max(1f, length * WholeLineShare);
                    if (above > 0) limit = Math.Min(limit, (ends[last] - above) / 2f);
                    if (best[length] <= limit) return true;
                    if (key.Length <= length * 2 && key.IndexOf(rest.Slice(0, length)) >= 0) return true;
                }
            }
            return false;
        }

        // A longer row below can make the opening rows an answer.
        // Count only non-numeric rows as competing dialogue.
        private static (bool Settled, bool Possible, int Below) FirstRows(string input, int length, int inputLen)
        {
            Span<int> ends = stackalloc int[MaxRows + 1], words = stackalloc int[MaxRows + 1];
            int rows = SplitRows(input, ends, words);
            int row = ends.Slice(0, rows + 1).IndexOf(length);
            int rest = row <= 0 ? inputLen - length : words[rows] - words[row];
            if (inputLen - length <= Reach(inputLen)) return (true, true, rest);
            if (row <= 0) return (false, false, rest);
            if (words[row] >= LineRowsShare * words[rows]) return (true, true, rest);
            if (length <= MinRowLetters) return (false, false, rest);
            for (int below = row + 1; below <= rows; below++)
                if (words[below] - words[below - 1] > length * LongerRow) return (false, false, rest);
            return (words[row] > (1 - LineRowsShare) * words[rows], true, rest);
        }

        // Cumulative lengths use normalized letters.
        // The words array excludes mostly numeric rows.
        private static int SplitRows(string input, Span<int> ends, Span<int> words)
        {
            int rows = 0, letters = 0, digits = 0;
            ends[0] = words[0] = 0;
            for (int i = 0; i <= input.Length; i++)
            {
                if (i < input.Length && (input[i] != '\n' || rows == MaxRows - 1))
                {
                    if (!CountsWhenNormalized(input[i], true)) continue;
                    letters++;
                    if (char.IsAsciiDigit(input[i])) digits++;
                    continue;
                }
                if (letters == 0) continue;
                rows++;
                ends[rows] = ends[rows - 1] + letters;
                words[rows] = words[rows - 1] + (digits * 2 > letters ? 0 : letters);
                letters = digits = 0;
            }
            return rows;
        }

        internal static bool EndsAtLineBreak(string input, int normalizedLength, bool isEng)
        {
            int count = 0;
            int i = 0;
            for (; i < input.Length && count < normalizedLength; i++)
                if (CountsWhenNormalized(input[i], isEng)) count++;
            for (; i < input.Length; i++)
            {
                char c = input[i];
                if (c == '\n') return true;
                if (CountsWhenNormalized(c, isEng)) return false;
            }
            return true;
        }

        private static bool CountsWhenNormalized(char c, bool isEng) =>
            isEng ? (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') : !char.IsWhiteSpace(c);

        internal static int CalculateLevenshteinDistance(ReadOnlySpan<char> source, ReadOnlySpan<char> target, int threshold)
        {
            int sourceLen = source.Length;
            int targetLen = target.Length;

            if (sourceLen == 0) return targetLen;
            if (targetLen == 0) return sourceLen;
            if (Math.Abs(sourceLen - targetLen) > threshold) return threshold + 1;

            if (sourceLen > targetLen)
            {
                var temp = source; source = target; target = temp;
                var tempLen = sourceLen; sourceLen = targetLen; targetLen = tempLen;
            }

            Span<int> prev = sourceLen < 512 ? stackalloc int[sourceLen + 1] : new int[sourceLen + 1];
            Span<int> curr = sourceLen < 512 ? stackalloc int[sourceLen + 1] : new int[sourceLen + 1];

            // Same diagonal band as OcrWeightedDistance.Calculate: exact within the threshold.
            int band = threshold >= sourceLen + targetLen ? sourceLen + targetLen : threshold;
            int outside = band + 1;

            for (int i = 0; i <= sourceLen; i++) prev[i] = i <= band ? i : outside;

            for (int j = 1; j <= targetLen; j++)
            {
                int lo = Math.Max(1, j - band);
                int hi = Math.Min(sourceLen, j + band);
                curr[lo - 1] = lo == 1 ? j : outside;
                int minInRow = curr[lo - 1];
                char targetChar = target[j - 1];

                for (int i = lo; i <= hi; i++)
                {
                    int cost = (source[i - 1] == targetChar) ? 0 : 1;
                    int d1 = curr[i - 1] + 1;
                    int d2 = prev[i] + 1;
                    int d3 = prev[i - 1] + cost;

                    int dist = (d1 < d2) ? d1 : d2;
                    if (d3 < dist) dist = d3;

                    curr[i] = dist;
                    if (dist < minInRow) minInRow = dist;
                }
                if (hi < sourceLen) curr[hi + 1] = outside;

                if (minInRow > threshold) return threshold + 1;
                var tempRow = prev; prev = curr; curr = tempRow;
            }

            return prev[sourceLen];
        }

        internal string NormalizeSelection(string text) =>
            LocalExactOnly ? LocalSourceText.Key(text, _localSource, anyLength: true) : NormalizeInput(text, isEng);

        internal bool TooShortAlone(string text) => LocalExactOnly && LocalSourceText.Key(text, _localSource).Length == 0;

        public static string NormalizeInput(string input, bool isEng)
        {
            if (string.IsNullOrEmpty(input)) return "";
            char[] rented = input.Length > 512 ? System.Buffers.ArrayPool<char>.Shared.Rent(input.Length) : null;
            Span<char> letters = rented ?? stackalloc char[512];
            string normalized = new(letters[..Normalize(input, isEng, letters)]);
            if (rented != null) System.Buffers.ArrayPool<char>.Shared.Return(rented);
            return normalized;
        }

        // English keeps lowercase letters and digits.
        // Other sources preserve all non-whitespace characters.
        internal static int Normalize(string input, bool isEng, Span<char> letters)
        {
            int count = 0;
            foreach (char c in input)
                if (CountsWhenNormalized(c, isEng)) letters[count++] = isEng && c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
            return count;
        }

        /// <summary>
        /// The game displays the speaker.
        /// Leave Header empty to avoid building a 488,000-key lookup mid-session.
        /// </summary>
        public MatchResult FindMatchWithHeaderSeparated(string ocrText, out string key)
        {
            key = "";
            var result = new MatchResult { Header = "", Content = "" };
            if (LocalExactOnly)
            {
                result.Content = FindClosestMatch(ocrText, out key);
                return result;
            }

            if (string.IsNullOrEmpty(ocrText)) return result;

            string[] lines = ocrText.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return result;
            if (lines.Length == 1)
            {
                result.Content = FindClosestMatch(lines[0], out key, out result.IsPartial);
                return result;
            }

            int maxLength = 0;
            int maxIndex = 0;
            if (!isEng)
            {
                for (int i = 0; i < lines.Length; i++)
                {
                    if (lines[i].Length > maxLength * 1.3)
                    {
                        maxLength = lines[i].Length;
                        maxIndex = i;
                    }
                }
                if (IsTitleCase(lines[maxIndex]) && IsEnglishLine(lines[maxIndex]) && maxIndex < lines.Length - 1)
                {
                    maxIndex++;
                }
            }
            else
            {
                if (lines[1].Length > lines[0].Length * 2)
                {
                    // A short first row may belong to the narration even when the rest is a line of its own.
                    if (TryGetNormalizedUnique(ocrText, out var whole, out var translation) && SameSurfaceText(whole, ocrText))
                    {
                        key = whole;
                        result.Content = translation;
                        return result;
                    }
                    maxIndex = 1;
                }
            }
            // Line breaks kept: the matcher accepts a shorter key the body starts with only where a line ends.
            string bodyText = string.Join("\n", lines.Skip(maxIndex));

            string bodyMatch = FindClosestMatch(bodyText, out string bodyKey, out bool isPartial);
            // A short English row ending in sentence punctuation
            // can be the start of spoken dialogue.
            if (string.IsNullOrEmpty(bodyMatch) && (isEng ? maxIndex > 0 && lines[0].TrimEnd() is [.., '.' or '!' or '?' or ',' or '…'] : maxIndex > 1))
            {
                bodyMatch = FindClosestMatch(string.Join("\n", isEng ? lines : lines.Skip(1)), out bodyKey, out isPartial);
            }
            key = bodyKey;
            result.Content = bodyMatch;
            result.IsPartial = isPartial;
            return result;
        }

        private static bool IsTitleCase(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            if (char.IsLetter(text[0]) && !char.IsUpper(text[0])) return false;
            return true;
        }

        private static bool IsEnglishLine(string text)
        {
            int engCount = 0;
            int len = 0;
            foreach (char c in text)
            {
                if (char.IsLetter(c))
                {
                    len++;
                    if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) engCount++;
                }
            }
            return len > 0 && ((double)engCount / len) > 0.8;
        }
    }
}
