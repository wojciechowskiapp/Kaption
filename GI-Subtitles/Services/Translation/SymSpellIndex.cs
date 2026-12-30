using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace GI_Subtitles.Services.Translation
{
    // Index up to two deletions from the first seven letters.
    // Shared variants narrow the candidates for exact distance checks.
    internal sealed class SymSpellIndex
    {
        private const int MaxEditDistance = 2;
        private const int PrefixLength = 7;
        private const int MostVariants = 1 + PrefixLength + PrefixLength * (PrefixLength - 1) / 2;
        private const int Groups = 256;

        private readonly LineLetters _letters;

        private readonly ulong[] _hashes;
        private readonly byte[] _lines;
        private readonly int[] _starts, _directory;
        private readonly int _directoryShift;

        public SymSpellIndex(LineLetters letters, int threads = 1)
        {
            _letters = letters;

            // Partition by the first hash byte before sorting.
            // Workers process consecutive line ranges.
            var next = new int[threads][];
            int From(int t) => (int)((long)letters.Count * t / threads);
            Parallel.For(0, threads, t =>
            {
                next[t] = new int[Groups];
                Span<ulong> variants = stackalloc ulong[MostVariants];
                for (int id = From(t); id < From(t + 1); id++)
                    foreach (ulong hash in variants[..Variants(letters[id], variants)]) next[t][hash >> 56]++;
            });
            var group = new int[Groups + 1];
            int total = 0;
            for (int g = 0; g < Groups; g++)
            {
                group[g] = total;
                foreach (int[] own in next) (own[g], total) = (total, total + own[g]);
            }
            group[Groups] = total;

            var all = new ulong[total];
            var lines = new int[total];
            Parallel.For(0, threads, t =>
            {
                Span<ulong> variants = stackalloc ulong[MostVariants];
                for (int id = From(t); id < From(t + 1); id++)
                    foreach (ulong hash in variants[..Variants(letters[id], variants)])
                    {
                        int at = next[t][hash >> 56]++;
                        (all[at], lines[at]) = (hash, id);
                    }
            });

            // Sort line IDs within each hash because the first equal match wins.
            var hashes = new int[Groups + 1];
            var bytes = new int[Groups + 1];
            var some = new ParallelOptions { MaxDegreeOfParallelism = threads };
            Parallel.For(0, Groups, some, g =>
            {
                Array.Sort(all, lines, group[g], group[g + 1] - group[g]);
                for (int from = group[g], to; from < group[g + 1]; from = to, hashes[g + 1]++)
                {
                    to = EndOf(all, from, group[g + 1]);
                    if (to - from > 1) Array.Sort(lines, from, to - from);
                    for (int i = from; i < to; i++) bytes[g + 1] += LineList.SizeOf(lines[i] - (i == from ? 0 : lines[i - 1] + 1));
                }
            });
            for (int g = 0; g < Groups; g++)
            {
                hashes[g + 1] += hashes[g];
                bytes[g + 1] += bytes[g];
            }

            int count = hashes[Groups];
            _hashes = new ulong[count];
            _starts = new int[count + 1];
            _starts[count] = bytes[Groups];
            _lines = new byte[bytes[Groups]];
            Parallel.For(0, Groups, some, g =>
            {
                int hash = hashes[g], at = bytes[g];
                for (int i = group[g]; i < group[g + 1]; i++)
                {
                    bool first = i == group[g] || all[i] != all[i - 1];
                    if (first) (_hashes[hash], _starts[hash++]) = (all[i], at);
                    at = LineList.Write(_lines, at, lines[i] - (first ? 0 : lines[i - 1] + 1));
                }
            });

            int bits = Math.Max(1, System.Numerics.BitOperations.Log2((uint)count + 1));
            _directoryShift = 64 - bits;
            _directory = new int[(1 << bits) + 1];
            foreach (ulong hash in _hashes) _directory[(hash >> _directoryShift) + 1]++;
            for (int d = 1; d < _directory.Length; d++) _directory[d] += _directory[d - 1];
        }

        private static int EndOf(ulong[] sorted, int from, int end)
        {
            int to = from + 1;
            while (to < end && sorted[to] == sorted[from]) to++;
            return to;
        }

        internal LineList LinesOf(ulong hash)
        {
            int first = (int)(hash >> _directoryShift);
            for (int i = _directory[first]; i < _directory[first + 1]; i++)
                if (_hashes[i] == hash) return new(_lines, _starts[i], _starts[i + 1]);
            return default;
        }

        // Emit each hash once, starting with the unchanged prefix.
        // Empty lines have no variants.
        internal static int Variants(ReadOnlySpan<char> line, Span<ulong> hashes)
        {
            ReadOnlySpan<char> prefix = Prefix(line);
            if (prefix.IsEmpty) return 0;
            hashes[0] = Hash(prefix, -1, -1);
            int count = 1;
            for (int i = 0; i < prefix.Length; i++)
            {
                if (!Add(hashes, ref count, Hash(prefix, i, -1)) || prefix.Length == 1) continue;
                for (int j = 0; j < prefix.Length; j++)
                    if (j != i) Add(hashes, ref count, Hash(prefix, i, j));
            }
            return count;
        }

        private static ReadOnlySpan<char> Prefix(ReadOnlySpan<char> line) => line[..Math.Min(line.Length, PrefixLength)];

        private static bool Add(Span<ulong> hashes, ref int count, ulong hash)
        {
            if (hashes[..count].Contains(hash)) return false;
            hashes[count++] = hash;
            return true;
        }

        // Mix FNV-1a so the leading bits distribute work evenly.
        private static ulong Hash(ReadOnlySpan<char> letters, int without, int andWithout)
        {
            ulong hash = 14695981039346656037UL;
            for (int i = 0; i < letters.Length; i++)
                if (i != without && i != andWithout) hash = (hash ^ letters[i]) * 1099511628211UL;
            hash = (hash ^ hash >> 32) * 0x9E3779B97F4A7C15UL;
            return hash ^ hash >> 29;
        }

        /// <summary>
        /// The index is immutable after construction and supports concurrent lookups.
        /// </summary>
        public bool TryFindMatch(string normalizedInput, out int entryIndex, out int editDistance)
        {
            entryIndex = -1;
            editDistance = int.MaxValue;
            if (string.IsNullOrEmpty(normalizedInput)) return false;

            // Prefer complete lines and keep the common settled case allocation-free.
            foreach (int idx in LinesOf(Hash(Prefix(normalizedInput), -1, -1)))
            {
                if (!_letters.Is(idx, normalizedInput)) continue;
                entryIndex = idx;
                editDistance = 0;
                return true;
            }

            Span<ulong> variants = stackalloc ulong[MostVariants];
            var candidates = new HashSet<int>();
            foreach (ulong hash in variants[..Variants(normalizedInput, variants)])
                foreach (int idx in LinesOf(hash))
                    if (Math.Abs(normalizedInput.Length - _letters.LengthOf(idx)) <= MaxEditDistance) candidates.Add(idx);
            if (candidates.Count == 0) return false;

            int bestDistance = MaxEditDistance + 1;
            int bestIndex = -1;

            foreach (int idx in candidates)
            {
                // A typed line may still grow. Ignore a missing suffix on a longer
                // candidate but count extra letters in the read.
                ReadOnlySpan<char> line = _letters[idx];
                line = line[..Math.Min(line.Length, normalizedInput.Length)];
                int dist = normalizedInput.StartsWith(line) ? normalizedInput.Length - line.Length
                    : LevenshteinDistance(normalizedInput, line, bestDistance);

                if (dist < bestDistance)
                {
                    bestDistance = dist;
                    bestIndex = idx;
                    if (dist == 0) break;
                }
            }

            if (bestIndex >= 0 && bestDistance <= MaxEditDistance)
            {
                entryIndex = bestIndex;
                editDistance = bestDistance;
                return true;
            }

            return false;
        }

        private static int LevenshteinDistance(ReadOnlySpan<char> s1, ReadOnlySpan<char> s2, int threshold)
        {
            if (s1.Length > s2.Length)
            {
                var shorter = s2;
                s2 = s1;
                s1 = shorter;
            }
            int len1 = s1.Length, len2 = s2.Length;
            if (len1 == 0) return len2;
            if (len2 - len1 > threshold) return threshold + 1;

            Span<int> prev = len1 < 256 ? stackalloc int[len1 + 1] : new int[len1 + 1];
            Span<int> curr = len1 < 256 ? stackalloc int[len1 + 1] : new int[len1 + 1];

            for (int i = 0; i <= len1; i++) prev[i] = i;

            for (int j = 1; j <= len2; j++)
            {
                curr[0] = j;
                int minInRow = j;
                char c2 = s2[j - 1];

                for (int i = 1; i <= len1; i++)
                {
                    int cost = (s1[i - 1] == c2) ? 0 : 1;
                    int d1 = curr[i - 1] + 1;
                    int d2 = prev[i] + 1;
                    int d3 = prev[i - 1] + cost;
                    int d = d1 < d2 ? d1 : d2;
                    if (d3 < d) d = d3;
                    curr[i] = d;
                    if (d < minInRow) minInRow = d;
                }

                if (minInRow > threshold) return threshold + 1;
                var tmp = prev; prev = curr; curr = tmp;
            }

            return prev[len1];
        }
    }
}
