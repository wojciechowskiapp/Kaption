using System;
using System.Globalization;
using System.Text;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Stamina
{
    // Require the manifest cap digit for digit.
    // Never substitute letters for digits in an uncertain reading.
    public static class StaminaTextParser
    {
        public const int MaxValueDigits = 4;

        /// <summary>The highest value a read may claim: the manifest's hold, else what four digits can show.</summary>
        public static int Ceiling(GameStamina stamina) => stamina?.Hold ?? 9999;

        public static bool TryParse(string text, GameStamina stamina, out int value)
        {
            value = 0;
            if (stamina == null || string.IsNullOrWhiteSpace(text)) return false;
            ReadOnlySpan<char> s = text.Normalize(NormalizationForm.FormKC).AsSpan().Trim();

            int i = 0, digits = 0, current = 0;
            while (i < s.Length && IsDigit(s[i]) && digits < MaxValueDigits)
            {
                current = current * 10 + (s[i] - '0');
                i++;
                digits++;
            }
            if (digits == 0 || (i < s.Length && IsDigit(s[i]))) return false;
            i = SkipSpaces(s, i);
            if (i >= s.Length || s[i] != '/') return false;
            i = SkipSpaces(s, i + 1);

            string cap = stamina.Max.ToString(CultureInfo.InvariantCulture);
            if (s.Length - i < cap.Length || !s.Slice(i, cap.Length).SequenceEqual(cap)) return false;
            i += cap.Length;
            // Only the plus button and divider may follow.
            // Even a separated digit in another script could extend the cap.
            for (; i < s.Length; i++)
                if (!char.IsWhiteSpace(s[i]) && s[i] != '+' && s[i] != '|') return false;

            if (current > Ceiling(stamina)) return false;
            value = current;
            return true;
        }

        private static bool IsDigit(char c) => c >= '0' && c <= '9';

        private static int SkipSpaces(ReadOnlySpan<char> s, int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            return i;
        }
    }
}
