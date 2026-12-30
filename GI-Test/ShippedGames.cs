using System;
using System.Collections.Generic;
using GI_Subtitles.Services.Games;

namespace GI_Test
{
    // Withdrawn games still ship profiles and data. Include them in tests even when the app hides them.
    // GameRegistryTests checks the actual embedded listing.
    internal static class ShippedGames
    {
        public static IReadOnlyList<GameManifest> Manifests()
        {
            var all = new List<GameManifest>(GameManifestLoader.LoadEmbedded());
            foreach (GameManifest m in all)
            {
                if (m.Status == GameManifest.StatusWithdrawn) m.Status = GameManifest.StatusLive;
            }
            return all;
        }

        public static GameRegistry Embedded() => GameRegistry.FromManifests(GameManifestLoader.LoadEmbedded());

        public static IDisposable Use() => GameRegistry.Use(GameRegistry.FromManifests(Manifests()));
    }
}
