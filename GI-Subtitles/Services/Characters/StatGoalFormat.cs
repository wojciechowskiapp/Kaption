using System;
using System.Globalization;
using System.Text;

namespace GI_Subtitles.Services.Characters
{
    public static class StatGoalFormat
    {
        public const char EnDash = '\u2013';
        public const char NarrowNoBreakSpace = '\u202F';
        public const char AtMost = '\u2264';

        // Match the website by rounding halves away from zero to two decimal places, dropping trailing zeros.
        // Polish groups thousands with U+202F and uses a decimal comma.
        public static string Number(double value, string language)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return "";
            if (value < 0) return "-" + Number(-value, language);
            bool polish = CharacterPageLink.IsPolish(language);
            double cents = Math.Round(value * 100, MidpointRounding.AwayFromZero);
            double whole = Math.Floor(cents / 100);
            string fraction = ((long)(cents - whole * 100)).ToString("00", CultureInfo.InvariantCulture).TrimEnd('0');
            string grouped = Group(((long)whole).ToString(CultureInfo.InvariantCulture), polish ? NarrowNoBreakSpace : ',');
            return fraction.Length > 0 ? grouped + (polish ? ',' : '.') + fraction : grouped;
        }

        private static string Group(string digits, char separator)
        {
            if (digits.Length < 4) return digits;
            var sb = new StringBuilder(digits.Length + digits.Length / 3);
            int head = digits.Length % 3;
            if (head > 0) sb.Append(digits, 0, head);
            for (int i = head; i < digits.Length; i += 3)
            {
                if (sb.Length > 0) sb.Append(separator);
                sb.Append(digits, i, 3);
            }
            return sb.ToString();
        }

        // Show the unit once per range. Only a lower bound can take a trailing plus sign.
        public static string Value(double? min, double? max, string unit, bool open, string language)
        {
            string value;
            if (min is double a && max is double b && a != b) value = Number(a, language) + EnDash + Number(b, language);
            else if (min is double low) value = Number(low, language);
            else if (max is double high) value = AtMost + Number(high, language);
            else return "";
            return value + (unit ?? "") + (open && min != null ? "+" : "");
        }

        public static string Value(StatGoal goal, string language) =>
            goal == null ? "" : Value(goal.Min, goal.Max, goal.Unit, goal.Open, language);
    }
}
