using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using GI_Subtitles.Models;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>
    /// A translated TextMap has no English dialogue graph to confirm guesses. Compare complete
    /// normalized utterances only. A single kana, time or negation can reverse the meaning.
    /// </summary>
    internal static class LocalSourceText
    {
        public static bool RequiresV6(string source) => source is "FR" or "IT" or "PT" or "TR" or "CHS" or "CHT";

        public static bool NeedsExactMatch(string source) => RequiresV6(source) || source is "ES" or "JP" or "DE" or "ID";

        internal static bool IsConfident(float score) => score is >= .90f and <= 1f;

        public static bool CanRead(IReadOnlyList<TextBlockInfo> dialogue)
        {
            if (dialogue == null || dialogue.Count == 0) return false;
            foreach (var block in dialogue)
                if (!IsConfident(block.Confidence)) return false;
            return true;
        }

        public static string Key(string raw, string source)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.Length > LocalTextMaps.MaxLineLength) return "";
            string text = raw.Normalize(NormalizationForm.FormKC);
            var buffer = new StringBuilder(text.Length);
            int letters = 0, kana = 0, han = 0;
            bool latin = source is not ("JP" or "CHS" or "CHT");
            bool separate = false, hasSpace = false;
            foreach (char c in text)
            {
                if (!char.IsLetterOrDigit(c))
                {
                    // Dropping the decimal point in 1.5 must never produce a match for 15.
                    if (buffer.Length > 0 && (latin || char.IsDigit(buffer[^1])))
                        separate = true;
                    continue;
                }
                if (separate && (latin || char.IsDigit(c)))
                {
                    buffer.Append(' ');
                    hasSpace = true;
                }
                separate = false;
                // Turkish distinguishes I/ı from İ/i even after case folding.
                buffer.Append(source == "TR" && c == 'I' ? 'ı'
                    : source == "TR" && c == 'İ' ? 'i' : char.ToLowerInvariant(c));
                if (c is >= '\u4e00' and <= '\u9fff') han++;
                if (char.IsLetter(c)) letters++;
                if (c is >= '\u3041' and <= '\u30ff') kana++;
            }
            // Suppress short OCR fragments and HUD labels. Keep digits and Latin word boundaries.
            if (buffer.Length > LocalTextMaps.MaxLineLength) return "";
            return source switch
            {
                "JP" when letters >= 5 && kana != 0 => buffer.ToString(),
                "CHS" or "CHT" when han >= 5 => buffer.ToString(),
                _ when latin && letters >= 8 && hasSpace => buffer.ToString(),
                _ => ""
            };
        }

        // Decide on the complete group before dropping any member. A veto or
        // a second translation invalidates every spelling, regardless of order.
        internal static void RemoveAmbiguous(Dictionary<string, string> entries, string source)
        {
            var groups = new Dictionary<string, string>(StringComparer.Ordinal);
            var rejected = new HashSet<string>(StringComparer.Ordinal);
            void Check(bool doubleS)
            {
                groups.Clear();
                foreach (var (key, text) in entries)
                {
                    string folded = CollisionKey(key, source, doubleS);
                    if (!groups.TryAdd(folded, text) && groups[folded] != text) groups[folded] = "";
                }
                foreach (string key in entries.Keys)
                    if (groups[CollisionKey(key, source, doubleS)].Length == 0) rejected.Add(key);
            }
            Check(false);
            if (source == "DE") Check(true);
            foreach (string key in rejected) entries.Remove(key);
        }

        // An accent lost by OCR must not silently change "sí" into "si". Only the ambiguity
        // check folds these marks. Reads still have to match the accented spelling exactly.
        public static string CollisionKey(string key, string source, bool doubleS = false)
        {
            if (source is "JP" or "CHS" or "CHT" || key.AsSpan().IndexOfAnyExceptInRange((char)0, (char)127) < 0) return key;
            var buffer = new StringBuilder(key.Length);
            foreach (char c in key.Normalize(NormalizationForm.FormD))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
                // The compatibility recognizer can read Straße as StraBe even above 99% confidence.
                if (source == "DE" && c == 'ß') buffer.Append(doubleS ? "ss" : "b");
                else buffer.Append(source == "TR" && c == 'ı' ? 'i' : c);
            }
            return buffer.ToString();
        }
    }
}
