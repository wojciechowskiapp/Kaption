using System;
using System.Runtime.CompilerServices;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>
    /// Charge less for likely OCR substitutions such as l/1 and O/0.
    /// Tuple lookups in the inner loop cost 2–5 ms per tick.
    /// </summary>
    public static class OcrWeightedDistance
    {
        // The 64 KB ASCII table avoids per-tick allocations and
        // stores symmetric substitution costs.
        private static readonly float[] AsciiConfusion = BuildAsciiConfusionTable();

        private static float[] BuildAsciiConfusionTable()
        {
            var t = new float[128 * 128];
            for (int i = 0; i < t.Length; i++) t[i] = 1.0f;
            for (int c = 0; c < 128; c++) t[(c << 7) | c] = 0.0f;

            // Lowercase glyph costs range from 0.1 for near-identical
            // shapes to 0.5 for partial similarity.

            Pair(t, 'l', '1', 0.1f);
            Pair(t, '0', 'o', 0.1f);
            Pair(t, 'i', 'l', 0.15f);
            Pair(t, 'i', '1', 0.15f);

            Pair(t, '5', 's', 0.2f);
            Pair(t, '8', 'b', 0.2f);
            Pair(t, '6', 'g', 0.2f);
            Pair(t, '2', 'z', 0.2f);
            Pair(t, '9', 'q', 0.25f);

            Pair(t, 'n', 'h', 0.3f);
            Pair(t, 'c', 'e', 0.3f);
            Pair(t, 'u', 'v', 0.3f);
            Pair(t, 'm', 'n', 0.3f);
            Pair(t, 'd', 'a', 0.35f);
            Pair(t, 'f', 't', 0.35f);

            Pair(t, 'r', 'n', 0.4f); // "rn" vs "m" at character level
            Pair(t, 'w', 'v', 0.4f);
            Pair(t, 'y', 'v', 0.45f);
            Pair(t, 'k', 'x', 0.5f);

            return t;
        }

        private static void Pair(float[] t, char a, char b, float cost)
        {
            t[(a << 7) | b] = cost;
            t[(b << 7) | a] = cost;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float GetSubstitutionCost(char a, char b)
        {
            if (a < 128 && b < 128)
            {
                return AsciiConfusion[(a << 7) | b];
            }

            // Accented characters outside the table still match themselves at zero cost.
            return a == b ? 0f : 1.0f;
        }

        /// <summary>
        /// Insertions and deletions cost one.
        /// A result above the threshold need not be an exact distance.
        /// </summary>
        public static float Calculate(ReadOnlySpan<char> source, ReadOnlySpan<char> target, float threshold)
        {
            int sourceLen = source.Length;
            int targetLen = target.Length;

            if (sourceLen == 0) return targetLen;
            if (targetLen == 0) return sourceLen;

            if (Math.Abs(sourceLen - targetLen) > threshold) return threshold + 1;

            // Use the shorter string to bound stack space.
            if (sourceLen > targetLen)
            {
                var temp = source; source = target; target = temp;
                var tempLen = sourceLen; sourceLen = targetLen; targetLen = tempLen;
            }

            Span<float> prev = sourceLen < 512 ? stackalloc float[sourceLen + 1] : new float[sourceLen + 1];
            Span<float> curr = sourceLen < 512 ? stackalloc float[sourceLen + 1] : new float[sourceLen + 1];

            // Every step off the diagonal costs at least one insertion or deletion. Skipping cells outside the band
            // preserves all distances within the threshold.
            int band = threshold >= sourceLen + targetLen ? sourceLen + targetLen : (int)threshold;
            float outside = threshold + 1f;

            for (int i = 0; i <= sourceLen; i++) prev[i] = i <= band ? i : outside;

            for (int j = 1; j <= targetLen; j++)
            {
                int lo = Math.Max(1, j - band);
                int hi = Math.Min(sourceLen, j + band);
                curr[lo - 1] = lo == 1 ? j : outside;
                float minInRow = curr[lo - 1];
                char targetChar = target[j - 1];

                for (int i = lo; i <= hi; i++)
                {
                    float subCost = GetSubstitutionCost(source[i - 1], targetChar);
                    float d1 = curr[i - 1] + 1.0f;      // insertion
                    float d2 = prev[i] + 1.0f;           // deletion
                    float d3 = prev[i - 1] + subCost;    // substitution (weighted)

                    float dist = d1 < d2 ? d1 : d2;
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

        /// <summary>
        /// For each read prefix, allow a shorter or longer key prefix to account for missing letters.
        /// Only the winning key needs this full comparison.
        /// </summary>
        public static void CalculateToStart(ReadOnlySpan<char> read, ReadOnlySpan<char> key, Span<float> best)
        {
            key = key.Slice(0, Math.Min(key.Length, read.Length * 2));
            Span<float> row = read.Length < 512 ? stackalloc float[read.Length + 1] : new float[read.Length + 1];
            for (int i = 0; i < row.Length; i++) best[i] = row[i] = i;
            for (int j = 1; j <= key.Length; j++)
            {
                float diagonal = row[0];
                row[0] = j;
                for (int i = 1; i < row.Length; i++)
                {
                    float dist = Math.Min(Math.Min(row[i], row[i - 1]) + 1f, diagonal + GetSubstitutionCost(read[i - 1], key[j - 1]));
                    diagonal = row[i];
                    row[i] = dist;
                    if (dist < best[i]) best[i] = dist;
                }
            }
        }

    }
}
