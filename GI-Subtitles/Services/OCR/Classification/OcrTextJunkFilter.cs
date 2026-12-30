using System;
using System.Collections.Generic;

namespace GI_Subtitles.Services.OCR.Classification
{
    /// <summary>
    /// In ZZZ the close button sits within half a glyph of the last row and widens it. Watermarks add false rows.
    /// Geometry keeps the original set if all blocks fail. Accent filtering may return an empty frame.
    /// </summary>
    public static class OcrTextJunkFilter
    {
        // Match entire labels so “Skip it.” survives.
        private static readonly HashSet<string> UiLabels =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "auto", "skip", "log", "menu", "close", "esc",
            };

        // Short mixed tokens such as UBHEN92 are usually watermarks.
        // Preserve longer identifiers.
        private const int MaxWatermarkTokenLength = 12;

        public static bool IsJunk(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return true;

            string t = text.Trim();

            if (t.Length < 2) return true;

            if (UiLabels.Contains(t)) return true;

            int letters = 0, digits = 0;
            bool hasWhitespace = false;
            foreach (char c in t)
            {
                if (char.IsLetter(c)) letters++;
                else if (char.IsDigit(c)) digits++;
                else if (char.IsWhiteSpace(c)) hasWhitespace = true;
            }

            if (letters == 0) return true;

            // UIDs, level counters and timers are mostly digits.
            if (digits >= letters) return true;

            if (!hasWhitespace && digits > 0 && t.Length <= MaxWatermarkTokenLength) return true;

            return false;
        }
    }
}
