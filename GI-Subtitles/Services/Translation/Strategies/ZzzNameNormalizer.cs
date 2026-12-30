using System;
using System.Linq;
using GI_Subtitles.Services.OCR.Classification;

namespace GI_Subtitles.Services.Translation.Strategies
{
    /// <summary>
    /// ZZZ's middots can read as -Remielle. Cached names can bypass the classifier, so strip decoration here too
    /// or the role lookup and speaker preload both fail.
    /// </summary>
    public sealed class ZzzNameNormalizer : INpcNameNormalizer
    {
        private static readonly char[] Separators = { ' ', ',', '.' };

        public string NormalizeFull(string rawName)
        {
            if (string.IsNullOrEmpty(rawName)) return string.Empty;
            return SpeakerNameDecoration.Strip(rawName).ToLowerInvariant();
        }

        public string ExtractFirstName(string rawName)
        {
            if (string.IsNullOrEmpty(rawName)) return string.Empty;

            string stripped = SpeakerNameDecoration.Strip(rawName);
            if (stripped.Length == 0) return string.Empty;

            string first = stripped
                .Split(Separators, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault() ?? string.Empty;
            return first.ToLowerInvariant();
        }
    }

    public static class NpcNameNormalizerFactory
    {
        /// <summary>
        /// Select by profile capability so aliases share the same name handling.
        /// </summary>
        public static INpcNameNormalizer Create(string game)
        {
            return GI_Subtitles.Services.Detection.GameRegionProfile.Get(game).StripsSpeakerNameDecoration
                ? (INpcNameNormalizer)new ZzzNameNormalizer()
                : new TrimNameNormalizer();
        }
    }
}
