using System;
using System.Drawing;

namespace GI_Subtitles.Services.Hints
{
    // Reset on appearance, movement or replacement.
    // Arm only after the pointer has been outside this card.
    public readonly record struct HintPointerState(bool Armed, bool StripOpen, bool Resting, Point RestAt, long? RestSinceMs, long? OutsideSinceMs)
    {
        /// <summary>The player is at the card: its clock waits and a pinned sheet stays at full strength.</summary>
        public bool Holds => StripOpen || Resting;

        internal static HintPointerState Away => new(true, false, false, default, null, null);
    }

    // Keep the card click-through. Only a deliberate hover opens the separate button strip.
    // Close it immediately in mouse-look so it cannot intercept game clicks.
    public static class HintInteractivity
    {
        public const int TickMs = 200;
        public const int RestMs = 400;
        public const int LeaveMs = 600;
        /// <summary>A hand on a mouse is never quite still: moving less than this many DIPs is still resting.</summary>
        public const double RestSlopDip = 4;

        // Use screen pixels for all bounds and convert slop at the card monitor's DPI.
        // Measure time with a monotonic clock.
        public static HintPointerState Next(HintPointerState state, bool pointerVisible, Point pointer, Rectangle card, Rectangle strip,
            long nowMs, int slopPx)
        {
            // Unarmed again: a pointer that comes back into view on the card did not travel to it.
            if (!pointerVisible) return default;

            if (card.Contains(pointer))
            {
                if (!state.Armed) return default;
                bool still = state.RestSinceMs.HasValue
                    && Math.Abs(pointer.X - state.RestAt.X) <= slopPx && Math.Abs(pointer.Y - state.RestAt.Y) <= slopPx;
                // A pointer on its way across starts a new rest at every look and so never finishes one.
                Point restAt = still ? state.RestAt : pointer;
                long restSince = still ? state.RestSinceMs.Value : nowMs;
                bool resting = nowMs - restSince >= RestMs;
                return new HintPointerState(true, state.StripOpen || resting, resting, restAt, restSince, null);
            }

            if (!state.StripOpen || strip.Contains(pointer)) return HintPointerState.Away with { StripOpen = state.StripOpen };

            long outsideSince = state.OutsideSinceMs ?? nowMs;
            return nowMs - outsideSince >= LeaveMs ? HintPointerState.Away : HintPointerState.Away with { StripOpen = true, OutsideSinceMs = outsideSince };
        }
    }
}
