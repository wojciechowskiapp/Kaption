using System;
using System.Drawing;
using GI_Subtitles.Core.Monitors;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Detection
{
    /// <summary>
    /// Use the measured game region.
    /// A single screenshot can capture our own window or miss later lines of dialogue.
    /// </summary>
    public static class AutoRegionService
    {
        /// <summary>The dialogue area as "x,y,w,h" screen pixels, ready for Config.</summary>
        public class Result
        {
            public bool Success { get; set; }

            public string DialogueRegion { get; set; }

            public string Resolution { get; set; }

            public string Method { get; set; }

            public string Error { get; set; }

            public bool NoGameWindow { get; set; }

            public bool GameMinimised { get; set; }

            /// <summary>A small window may be a launcher or splash screen.</summary>
            public bool WindowTooSmall { get; set; }

            public bool OffScreen { get; set; }

            /// <summary>The game's client area the block was placed on (screen pixels).</summary>
            public Rectangle Client { get; set; }

            public static Result Failed(string error) => new Result { Success = false, Error = error };

            public static Result Succeeded(string dialogue, string resolution, string method) => new Result
            {
                Success = true,
                DialogueRegion = dialogue,
                Resolution = resolution,
                Method = method,
            };
        }

        /// <summary>
        /// Look up windows off the UI thread.
        /// A matching title alone can belong to another application.
        /// </summary>
        public static Result Detect(string gameId)
        {
            var profile = GameRegionProfile.Get(gameId);

            GameWindowState state;
            GameWindowDetector.WindowInfo? windowInfo;
            try
            {
                (state, windowInfo) = GameWindowDetector.FindGameClient(profile);
            }
            catch (Exception ex)
            {
                // The player sees this result directly. It does not need a Sentry report.
                Logger.Log.Warn($"Dialogue area: window lookup failed for {profile.GameId}: {ex.Message}");
                return Result.Failed($"Window detection error: {ex.Message}");
            }
            if (state == GameWindowState.Minimised)
                return new Result { Success = false, Error = "The game is minimised.", GameMinimised = true };
            if (windowInfo == null)
                return new Result { Success = false, Error = "Game window not found. Make sure the game is running.", NoGameWindow = true };

            var wi = windowInfo.Value;
            var client = new Rectangle(wi.GameX, wi.GameY, wi.GameW, wi.GameH);
            PlacementResult placed = DialogueAreaPlacement.Place(profile, client,
                DesktopState.VirtualScreen, DialogueAreaPlacement.MonitorBounds());
            if (placed.Status == PlacementStatus.Unusable)
                return new Result { Success = false, Error = "The game's window is too small.", WindowTooSmall = true };
            if (placed.Status == PlacementStatus.OffScreen)
                return new Result { Success = false, Error = "The game's window is mostly off the screen.", OffScreen = true };

            string dialogue = DialogueArea.Format(placed.Area);
            Logger.Log.Info($"Dialogue area for {profile.GameId}: {dialogue} on a {wi.GameW}x{wi.GameH} window (measured block).");
            var result = Result.Succeeded(dialogue, $"{wi.GameW}×{wi.GameH}", "measured block");
            result.Client = client;
            return result;
        }

        public static string PlaceBlock(GameRegionProfile profile, Rectangle client, Rectangle desktop)
        {
            PlacementResult placed = DialogueAreaPlacement.Place(profile, client, desktop);
            return placed.Status == PlacementStatus.Placed ? DialogueArea.Format(placed.Area) : null;
        }
    }
}
