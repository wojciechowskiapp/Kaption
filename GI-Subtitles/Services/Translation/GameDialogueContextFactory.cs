using GI_Subtitles.Common;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>
    /// The manifest's desktop.dialogueContext selects the prediction strategy.
    /// </summary>
    public static class GameDialogueContextFactory
    {
        private const string LegacyDefaultGame = "genshin";

        /// <summary>
        /// Default only missing game IDs to Genshin. Unknown games or unsupported strategies must disable prediction
        /// without bypassing the bundle identity check.
        /// </summary>
        public static IGameDialogueContext Create(string game)
        {
            string normalized = (game ?? string.Empty).Trim().ToLowerInvariant();

            if (string.IsNullOrEmpty(normalized))
                return new NormalizedDialogueContext(expectedGame: LegacyDefaultGame);

            var registry = GameRegistry.Current;
            GameManifest manifest = registry.FindByWireId(normalized);
            if (manifest?.Desktop?.DialogueContext == GameDesktop.Passthrough)
            {
                // Use the profile to handle ornamented names such
                // as ZZZ's OCR reading of -Remielle.
                return new NormalizedDialogueContext(
                    expectedGame: normalized,
                    nextResolver: null,
                    questFmt: null,
                    nameNorm: Strategies.NpcNameNormalizerFactory.Create(normalized),
                    disambig: null);
            }

            if (manifest != null)
            {
                Logger.Log.Error(
                    $"Game '{game}' asks for dialogue strategy '{manifest.Desktop?.DialogueContext}', which this build " +
                    "doesn't have; the bundle-meta gate will refuse its bundle.");
                // A colon cannot occur in a wire ID, so even the unsupported
                // game's own bundle will fail validation.
                return new NormalizedDialogueContext(expectedGame: normalized + ":unsupported-strategy");
            }
            Logger.Log.Error(
                $"Unknown game '{game}' — using unrecognized identifier as expected bundle game; " +
                "the bundle-meta gate will refuse any real bundle. " +
                $"Fix Config[\"Game\"] to one of: {string.Join(", ", registry.WireIds)}.");
            return new NormalizedDialogueContext(expectedGame: normalized);
        }
    }
}
