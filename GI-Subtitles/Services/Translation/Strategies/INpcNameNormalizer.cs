using System;
using System.Linq;

namespace GI_Subtitles.Services.Translation.Strategies
{
    /// <summary>
    /// Use identical normalization when building the name
    /// index and preloading a speaker from OCR.
    /// </summary>
    public interface INpcNameNormalizer
    {
        string NormalizeFull(string rawName);

        /// <summary>First names survive OCR noise in trailing roles and titles.</summary>
        string ExtractFirstName(string rawName);
    }

    public sealed class TrimNameNormalizer : INpcNameNormalizer
    {
        private static readonly char[] Separators = { ' ', ',', '.' };

        public string NormalizeFull(string rawName)
        {
            if (string.IsNullOrEmpty(rawName)) return string.Empty;
            return rawName.Trim().ToLowerInvariant();
        }

        public string ExtractFirstName(string rawName)
        {
            if (string.IsNullOrEmpty(rawName)) return string.Empty;
            string first = rawName
                .Trim()
                .Split(Separators, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault() ?? string.Empty;
            return first.ToLowerInvariant();
        }
    }
}
