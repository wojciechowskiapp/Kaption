using System.Drawing;

namespace GI_Subtitles.Services.Detection
{
    public enum DialogueAreaMode
    {
        Auto,
        /// <summary>
        /// Kaption may widen a drawing to fit the text, but never shrink or relocate it.
        /// </summary>
        Hand,
        Exact,
    }

    public enum AreaOrigin
    {
        Placed,
        Followed,
        Widened,
        Drawn,
        Typed,
        Chosen,
        /// <summary>
        /// Restoring the original drawing counts separately from choosing a mode.
        /// </summary>
        Undone,
        /// <summary>The saved frame fits no screen now.</summary>
        Lost,
        /// <summary>Its screen is back.</summary>
        Returned,
    }

    public enum AreaHold
    {
        None,
        TooSmall,
        OffScreen,
    }

    public enum AreaPlaceFailure { None, NoWindow, Minimised, TooSmall, OffScreen }

    public readonly record struct PlaceContext(
        DialogueAreaMode Mode, bool KnownGame, bool HandDecided, bool DevSkipGameGate, bool CloudSession, bool Busy);

    public static class DialogueArea
    {
        /// <summary>
        /// Without a stored mode, treat any area we cannot
        /// identify as our own as a player drawing.
        /// </summary>
        public static DialogueAreaMode ModeOf(string stored, string region, string filledByKaption)
        {
            switch (stored?.Trim().ToLowerInvariant())
            {
                case "auto": return DialogueAreaMode.Auto;
                case "hand": return DialogueAreaMode.Hand;
                case "exact": return DialogueAreaMode.Exact;
            }
            if (!CaptureRegionValidator.TryParse(region, out _, out _, out _, out _)) return DialogueAreaMode.Auto;
            return !string.IsNullOrEmpty(filledByKaption) && region == filledByKaption ? DialogueAreaMode.Auto : DialogueAreaMode.Hand;
        }

        public static string Name(DialogueAreaMode mode) => mode switch
        {
            DialogueAreaMode.Hand => "hand",
            DialogueAreaMode.Exact => "exact",
            _ => "auto",
        };

        /// <summary>
        /// A cloud session shows a stream window.
        /// Leave its area alone and never change a frame during manual selection.
        /// </summary>
        public static bool MayPlace(in PlaceContext c) =>
            c.KnownGame && !c.DevSkipGameGate && !c.CloudSession && !c.Busy && c.Mode switch
            {
                DialogueAreaMode.Auto => true,
                DialogueAreaMode.Hand => !c.HandDecided,
                _ => false,
            };

        /// <summary>
        /// Cache only the window used for placement. A manual edit needs a fresh lookup.
        /// </summary>
        public static void SyncCaches(in AreaChange c, DialogueAreaFollow follow, DialogueAreaWatch watch)
        {
            if (c.Origin is AreaOrigin.Placed or AreaOrigin.Followed)
            {
                if (!c.Client.IsEmpty)
                {
                    follow.MarkPlaced(c.Client);
                    watch.MarkDecided(c.Client);
                    return;
                }
            }
            else if (c.Origin == AreaOrigin.Widened) return;
            follow.Reset();
            watch.Forget();
        }

        public static string Format(Rectangle r) => $"{r.X},{r.Y},{r.Width},{r.Height}";

        public static Rectangle? Parse(string region) =>
            CaptureRegionValidator.TryParse(region, out int x, out int y, out int w, out int h) ? new Rectangle(x, y, w, h) : null;

        public static Rectangle? Parse(string[] region) =>
            CaptureRegionValidator.TryParse(region, out int x, out int y, out int w, out int h) ? new Rectangle(x, y, w, h) : null;
    }
}
