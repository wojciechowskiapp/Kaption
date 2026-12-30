using System;
using System.Globalization;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Stamina
{
    // Keep the reading in the URL fragment so the browser never sends it to the server.
    public static class StaminaLinks
    {
        public static bool HasTimerPage(GameManifest game) => game?.Stamina != null && !string.IsNullOrWhiteSpace(game.Site?.Hub);

        public static string TimerUrl(GameManifest game, string uiLanguage) =>
            HasTimerPage(game)
                ? $"{CharacterPageLink.Site}/{(CharacterPageLink.IsPolish(uiLanguage) ? "pl/narzedzia/licznik-energii" : "tools/stamina-timer")}/{game.Site.Hub.Trim()}/"
                : null;

        // Match readingFromFragment with v for value, t for Unix seconds and n for seconds to the next point (minimum 1).
        // Optional s records a later confirmation without shifting the original reading time.
        public static string TimerUrl(GameManifest game, string uiLanguage, StaminaReading reading, DateTimeOffset? seenAt = null)
        {
            string page = TimerUrl(game, uiLanguage);
            if (page == null || reading == null) return page;
            long at = reading.At.ToUnixTimeSeconds();
            string seen = seenAt is DateTimeOffset s && s.ToUnixTimeSeconds() > at
                ? string.Create(CultureInfo.InvariantCulture, $"&s={s.ToUnixTimeSeconds()}")
                : string.Empty;
            return string.Create(CultureInfo.InvariantCulture,
                $"{page}#v={reading.Value}&t={at}&n={Math.Max(1, (long)Math.Round(reading.NextInSeconds))}{seen}");
        }
    }
}
