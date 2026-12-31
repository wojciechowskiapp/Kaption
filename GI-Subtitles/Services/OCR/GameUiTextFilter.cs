using System;
using System.Collections.Generic;

namespace GI_Subtitles.Services.OCR
{
    /// <summary>
    /// Common words such as “wish” occur in speech.
    /// Treating them as UI makes subtitles disappear mid-conversation.
    /// </summary>
    public static class GameUiTextFilter
    {
        // Unambiguous menu phrases can match within longer strings.
        private static readonly string[] GameUIPhrases = new[]
        {
            "base atk", "crit rate", "crit dmg", "energy recharge", "elemental mastery",
            "adventurer handbook", "battle pass", "party setup", "co-op",
        };

        // Limit individual keywords to whole tokens in short labels.
        private static readonly HashSet<string> GameUIWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "attributes", "constellation", "polearm", "claymore", "refinement",
        };

        private const int GameUIWordGateLength = 40;

        /// <summary>A speaker can make even “No.” a line of dialogue.</summary>
        public static bool IsLikelyGameUI(string text, string speaker = null)
        {
            if (string.IsNullOrEmpty(text)) return true;
            string trimmed = text.Trim();
            if (trimmed.Length < 4) return !IsShortReply(trimmed, speaker);

            int letters = 0;
            int digits = 0;
            foreach (char c in trimmed)
            {
                if (char.IsLetter(c)) letters++;
                else if (char.IsDigit(c)) digits++;
            }

            // Digit-heavy text usually comes from HP bars, levels or timers.
            if (digits > 0 && digits >= letters) return true;

            if (trimmed.Length < 10 && digits > 0) return true;

            string lower = trimmed.ToLowerInvariant();

            foreach (var phrase in GameUIPhrases)
            {
                if (lower.Contains(phrase)) return true;
            }

            if (trimmed.Length <= GameUIWordGateLength)
            {
                if (ContainsGameUIWord(lower)) return true;
            }

            return false;
        }

        // Below four letters only an exact pack match counts.
        private static bool IsShortReply(string trimmed, string speaker)
        {
            if (string.IsNullOrWhiteSpace(speaker))
                return trimmed is [var first, var second, '!' or '?'] && char.IsLetter(first) && char.IsLetter(second);
            if (trimmed.Length < 2 || trimmed[^1] is not ('.' or '!' or '?')) return false;
            bool letter = false;
            foreach (char c in trimmed)
            {
                if (char.IsDigit(c)) return false;
                letter |= char.IsLetter(c);
            }
            return letter;
        }

        private static bool ContainsGameUIWord(string lowerText)
        {
            int i = 0;
            int n = lowerText.Length;
            while (i < n)
            {
                while (i < n && !char.IsLetter(lowerText[i])) i++;
                int start = i;
                while (i < n && char.IsLetter(lowerText[i])) i++;
                if (i > start)
                {
                    string token = lowerText.Substring(start, i - start);
                    if (GameUIWords.Contains(token)) return true;
                }
            }
            return false;
        }
    }
}
