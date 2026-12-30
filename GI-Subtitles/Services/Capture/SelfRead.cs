using System;
using GI_Subtitles.Services.Translation;

namespace GI_Subtitles.Services.Capture
{
    /// <summary>
    /// On eight lines, self-reads scored 0.97–1.00 and English against Polish at most 0.26.
    /// A threshold of 0.8 allows OCR errors. Keep this per-read check allocation-free.
    /// </summary>
    public static class SelfRead
    {
        /// <summary>Short lines match too often by chance.</summary>
        public const int MinLetters = 12;
        public const double MinSimilarity = 0.8;
        private const int MaxLetters = 512;

        /// <summary>
        /// Predictions lack a source. Names and untranslated lines can match
        /// the game itself, so neither proves a self-read.
        /// </summary>
        public static bool Looks(ReadOnlySpan<char> read, ReadOnlySpan<char> shown, ReadOnlySpan<char> source)
        {
            Span<char> shownBuffer = stackalloc char[MaxLetters], readBuffer = stackalloc char[MaxLetters], sourceBuffer = stackalloc char[MaxLetters];
            ReadOnlySpan<char> line = Letters(shown, shownBuffer), text = Letters(read, readBuffer), origin = Letters(source, sourceBuffer);
            if (line.Length < MinLetters || text.Length == 0 || origin.Length == 0) return false;
            return !Holds(origin, line) && Holds(text, line);
        }

        // Allow surrounding text such as a speaker name.
        private static bool Holds(ReadOnlySpan<char> text, ReadOnlySpan<char> line)
        {
            float allowed = (float)((1 - MinSimilarity) * line.Length);
            if (text.Length <= line.Length) return OcrWeightedDistance.Calculate(line, text, allowed) <= allowed;
            for (int start = 0; start + line.Length <= text.Length; start++)
                if (OcrWeightedDistance.Calculate(line, text.Slice(start, line.Length), allowed) <= allowed) return true;
            return false;
        }

        private static ReadOnlySpan<char> Letters(ReadOnlySpan<char> text, Span<char> into)
        {
            int n = 0;
            foreach (char c in text)
            {
                if (!char.IsLetterOrDigit(c)) continue;
                if (n == into.Length) break;
                into[n++] = char.ToLowerInvariant(c);
            }
            return into.Slice(0, n);
        }
    }

    /// <summary>Remembers what the line on screen was translated from, to tell the app's own line from the game's.</summary>
    public sealed class SelfReadTripwire
    {
        private string _source;

        /// <summary>
        /// Keep the original source for an unchanged subtitle. Replacing it with a self-read would hide the loop.
        /// A prediction takes its first confirming read as the source.
        /// </summary>
        public void LineDecided(string read, bool readGaveTheLine, bool lineChanged)
        {
            if (lineChanged) _source = readGaveTheLine ? read : null;
            else if (readGaveTheLine && _source == null) _source = read;
        }

        public bool IsOwnLine(ReadOnlySpan<char> read, ReadOnlySpan<char> shown) => SelfRead.Looks(read, shown, _source);
    }
}
