using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using GI_Subtitles.Services.Today;

namespace GI_Subtitles.Services.Characters
{
    public static class NewestCharacters
    {
        // Keep a character marked new for one game version.
        internal const int NewForDays = 42;

        // Hide unreleased characters to avoid spoilers
        // and elementless avatars because they have no build.
        public static IReadOnlyList<CharacterRecord> Pick(CharacterCatalog catalog, DateTimeOffset now, int count) =>
            catalog.Characters.Where(c => FarmCardBuilder.IsReleased(c, now) && !string.IsNullOrEmpty(c.Element))
                .OrderByDescending(c => c.ReleaseDate, StringComparer.Ordinal) // yyyy-MM-dd, "" last
                .ThenByDescending(c => c.Rarity).ThenBy(c => c.Name, StringComparer.Ordinal)
                .Take(count).ToList();

        public static bool IsNew(CharacterRecord c, DateTimeOffset now) =>
            DateTime.TryParseExact(c.ReleaseDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var day)
            && day <= now.UtcDateTime && now.UtcDateTime < day.AddDays(NewForDays);
    }
}
