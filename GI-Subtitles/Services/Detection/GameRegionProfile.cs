using System;
using System.Collections.Generic;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Detection
{
    /// <summary>
    /// Region fractions use the centred 16:9 area inside the game window,
    /// including on ultrawide and taller displays.
    /// </summary>
    public class GameRegionProfile
    {
        /// <summary>
        /// Keep the game folder's casing on disk.
        /// The backend, R2 and dialogue factory use the lowercase ID.
        /// </summary>
        public string GameId { get; set; }

        public string DisplayName { get; set; }

        /// <summary>
        /// Accept alternate spellings from hand-edited config. Lookup already ignores case.
        /// </summary>
        public string[] Aliases { get; set; }

        /// <summary>Win32 process names to search for (without .exe).</summary>
        public string[] ProcessNames { get; set; }

        public string[] WindowTitles { get; set; }

        /// <summary>
        /// Generic executables such as Client-Win64-Shipping also need a matching window title.
        /// </summary>
        public bool RequiresWindowTitle { get; set; }

        public double DialogueXPct { get; set; }

        public double DialogueYPct { get; set; }

        public double DialogueWPct { get; set; }

        public double DialogueHPct { get; set; }

        /// <summary>
        /// Measured bounds include the speaker and all body rows in the
        /// same 16:9 fractions. Null means unmeasured.
        /// </summary>
        public RegionFraction? DialogueText { get; set; }

        // A 500 ms stability window suits Genshin's 1–2 s typewriter effect but can miss entire Star Rail lines.
        // Null uses global timing. Explicit player settings override both.

        public int? OcrIntervalMs { get; set; }

        /// <summary>
        /// A shorter window reacts faster but can show partially typed lines.
        /// </summary>
        public int? StabilityWindowFrames { get; set; }

        public int? StableFramesChain { get; set; }

        public int? StableFramesDefault { get; set; }

        public double? ForceOcrAfterSeconds { get; set; }

        // Missing manifest fields must inherit safe defaults.
        // A zero pad can overlap the capture area and stall OCR.

        public bool UsesGeometryClassifier { get; set; } = false;

        /// <summary>
        /// Name decoration affects role lookup independently of
        /// how the classifier locates the speaker.
        /// </summary>
        public bool StripsSpeakerNameDecoration { get; set; } = false;

        /// <summary>
        /// WPF logical pixels from the capture top to the overlay top.
        /// Negative values lift the overlay.
        /// </summary>
        public int SubtitlePadVertical { get; set; } = -140;

        /// <summary>
        /// Sunlit scenery can colour WuWa body text like a name.
        /// Restrict candidates to the top row unless geometry wins.
        /// </summary>
        public bool UsesSpeakerRowClassifier { get; set; } = false;

        /// <summary>A speaker and role can share the first printed row with the dialogue.</summary>
        public bool UsesInlineSpeakerClassifier { get; set; }

        /// <summary>Names and dialogue are centred independently, even when a choice shares the same row.</summary>
        public bool UsesCentredRowClassifier { get; set; }

        /// <summary>
        /// Star Rail's capture includes the energy counter. Geometry always filters HUD noise.
        /// </summary>
        public bool FiltersOcrJunk { get; set; } = false;

        /// <summary>
        /// Star Rail prompts can enter the right edge of the dialogue area.
        /// The speaker-row classifier always excludes them.
        /// </summary>
        public bool DropsSideRows { get; set; } = false;

        /// <summary>
        /// Genshin maps, menus and items also match pack keys.
        /// Require dialogue evidence before showing them.
        /// </summary>
        public bool RequiresDialogueEvidence { get; set; } = false;

        /// <summary>
        /// Treat fading text as empty so it cannot become the baseline for detecting changes.
        /// </summary>
        public bool RejectsFadedReads { get; set; } = false;

        /// <summary>
        /// Checking for new letters to the right catches 99% of unfinished Genshin lines, 84% in Star Rail
        /// and about 60% in WuWa, where letters fade in.
        /// </summary>
        public bool WatchesTyping { get; set; } = false;

        // Missing session thresholds inherit these defaults.
        // Zero disables the corresponding notice.

        /// <summary>
        /// Allow 30 seconds because launch screens can leave the dialogue
        /// strip black for 10–20 seconds after auto-start.
        /// </summary>
        public int CheckBlackSeconds { get; set; } = 30;

        /// <summary>
        /// Only distinct consecutive spoken lines without a pack
        /// hit count toward the language warning.
        /// </summary>
        public int CheckUnmatchedReads { get; set; } = 20;

        /// <summary>
        /// Count foreground seconds only for the first-install dialogue notice.
        /// </summary>
        public int CheckQuietSeconds { get; set; } = 60;

        // Manifest order determines picker and inventory order for both beta and live games.

        public static GameRegionProfile Get(string gameId)
        {
            // Hand-edited config can include padding.
            string key = gameId?.Trim();
            var profile = string.IsNullOrEmpty(key) ? null : GameRegistry.Current.ProfileOf(key);
            if (profile != null)
                return profile;

            // Unknown games inherit the default accent classifier and vision settings.
            return new GameRegionProfile
            {
                GameId = gameId ?? "Unknown",
                DisplayName = gameId ?? "Unknown",
                ProcessNames = new string[0],
                WindowTitles = new string[0],
                DialogueXPct = 0.15,
                DialogueYPct = 0.75,
                DialogueWPct = 0.70,
                DialogueHPct = 0.20,
            };
        }

        public static GameRegionProfile ForCurrentGame()
            => Get(Core.Config.Config.Get<string>("Game", "Genshin"));

        public static string DisplayNameOf(string gameId)
        {
            var profile = string.IsNullOrEmpty(gameId) ? null : GameRegistry.Current.ProfileOf(gameId);
            return profile != null ? profile.DisplayName ?? gameId : gameId;
        }

        public static IEnumerable<string> RegisteredGameIds
        {
            get
            {
                foreach (var p in GameRegistry.Current.Profiles) yield return p.GameId;
            }
        }

        public static IReadOnlyList<GameRegionProfile> RegisteredProfiles => GameRegistry.Current.Profiles;
    }
}
