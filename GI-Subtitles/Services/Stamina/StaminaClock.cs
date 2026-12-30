using System;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Stamina
{
    // Allow a full interval after observing a point arrive.
    // Estimate half an interval when its timing is unknown.
    public sealed record StaminaReading(int Value, DateTimeOffset At, double NextInSeconds);

    // Match the website's timer. Count whole points, stop regeneration
    // at the cap and preserve values above it.
    public static class StaminaClock
    {
        private static DateTimeOffset FirstTick(StaminaReading r) => r.At + TimeSpan.FromSeconds(r.NextInSeconds);

        public static int ValueAt(GameStaminaPool pool, StaminaReading r, DateTimeOffset t)
        {
            if (r.Value >= pool.Max || t < FirstTick(r)) return r.Value;
            long points = 1 + (long)Math.Floor((t - FirstTick(r)).TotalSeconds / pool.RegenSeconds);
            return (int)Math.Min(pool.Max, r.Value + points);
        }

        // Return the reading time for a target already reached
        // and null for one regeneration cannot reach.
        public static DateTimeOffset? ReachAt(GameStaminaPool pool, StaminaReading r, int target)
        {
            if (target <= r.Value) return r.At;
            if (target > pool.Max) return null;
            return FirstTick(r) + TimeSpan.FromSeconds((double)(target - r.Value - 1) * pool.RegenSeconds);
        }

        public static DateTimeOffset FullAt(GameStaminaPool pool, StaminaReading r) => ReachAt(pool, r, pool.Max) ?? r.At;

        // Seconds to the next point, or null at or above the cap.
        public static double? NextInAt(GameStaminaPool pool, StaminaReading r, DateTimeOffset t)
        {
            if (ValueAt(pool, r, t) >= pool.Max) return null;
            DateTimeOffset first = FirstTick(r);
            if (t < first) return (first - t).TotalSeconds;
            double into = (t - first).TotalSeconds % pool.RegenSeconds;
            return pool.RegenSeconds - into;
        }

        public static double UnknownPhase(GameStaminaPool pool) => pool.RegenSeconds / 2.0;
    }
}
