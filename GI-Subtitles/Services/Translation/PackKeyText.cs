using System;
using System.Text.RegularExpressions;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>
    /// Match the pack builder's cleanString(pickGender(s)).trim(). Keep the male branch, colour contents and {NICKNAME}.
    /// Remove other placeholders, unbreak tags and #. Convert literal \n to a line break.
    /// </summary>
    public static partial class PackKeyText
    {
        private const string NickSentinel = "\u0001NICK\u0001";

        public static bool MayDiffer(string raw) =>
            !string.IsNullOrEmpty(raw) && raw.AsSpan().IndexOfAny('{', '<', '\\') >= 0;

        public static string Clean(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return raw ?? "";
            string t = raw;
            if (t.Contains("{M#", StringComparison.Ordinal))
            {
                t = GenderPair().Replace(t, "$1");
                t = FemaleOnly().Replace(t, "");
                t = MaleOnly().Replace(t, "$1");
            }
            t = t.Replace("{NICKNAME}", NickSentinel, StringComparison.Ordinal);
            t = ColorTag().Replace(t, "$1");
            t = Placeholder().Replace(t, "");
            t = Unbreak().Replace(t, "");
            t = t.Replace("#", "", StringComparison.Ordinal)
                 .Replace("\\n", "\n", StringComparison.Ordinal)
                 .Replace(NickSentinel, "{NICKNAME}", StringComparison.Ordinal);
            return t.Trim();
        }

        [GeneratedRegex(@"\{M#([^{}]*?)\}\{F#[^{}]*?\}", RegexOptions.CultureInvariant)]
        private static partial Regex GenderPair();

        [GeneratedRegex(@"\{F#[^{}]*?\}", RegexOptions.CultureInvariant)]
        private static partial Regex FemaleOnly();

        [GeneratedRegex(@"\{M#([^{}]*?)\}", RegexOptions.CultureInvariant)]
        private static partial Regex MaleOnly();

        [GeneratedRegex(@"<color=[^>]*?>(.*?)</color>", RegexOptions.CultureInvariant)]
        private static partial Regex ColorTag();

        [GeneratedRegex(@"\{[^{}]*?\}", RegexOptions.CultureInvariant)]
        private static partial Regex Placeholder();

        [GeneratedRegex(@"</?unbreak>", RegexOptions.CultureInvariant)]
        private static partial Regex Unbreak();
    }
}
