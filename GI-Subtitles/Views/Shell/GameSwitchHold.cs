using System;
using GI_Subtitles.Services.Detection;

namespace GI_Subtitles.Views.Shell
{
    // Save game selection immediately but hold auto-start until restart.
    // The reader and translations still belong to the loaded game.
    public static class GameSwitchHold
    {
        // Ignore aliases and case when comparing saved and loaded games.
        public static bool AwaitsRestart(string loadedGame, string savedGame) =>
            !string.Equals(Canonical(loadedGame), Canonical(savedGame), StringComparison.OrdinalIgnoreCase);

        public static bool AutoStartEnabled(bool settingOn, bool switchPending) => settingOn && !switchPending;

        private static string Canonical(string game)
        {
            string id = string.IsNullOrWhiteSpace(game) ? "Genshin" : game.Trim();
            return GameRegionProfile.Get(id).GameId ?? id;
        }
    }
}
