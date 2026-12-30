using System;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Stamina
{
    public enum StaminaNoticeStep
    {
        Idle,
        Sleep,
        /// <summary>Due, but subtitles run, a game is in front or Windows says not now: try again shortly.</summary>
        Wait,
        Show,
    }

    public readonly record struct StaminaNoticeDecision(StaminaNoticeStep Step, DateTimeOffset? At);

    // Notify once per fill. Arm only before the lead window because players
    // who just saw a nearly full pool need no reminder.
    public static class StaminaNotice
    {
        public static bool Arms(GameStaminaPool pool, StaminaReading reading, TimeSpan lead) =>
            pool != null && reading != null && reading.Value < pool.Max && StaminaClock.FullAt(pool, reading) - reading.At > lead;

        public static DateTimeOffset DueAt(GameStaminaPool pool, StaminaReading reading, TimeSpan lead) =>
            StaminaClock.FullAt(pool, reading) - lead;

        public static StaminaNoticeDecision Next(GameStaminaPool pool, StaminaReading reading, bool armed, bool enabled, TimeSpan lead,
            DateTimeOffset now, bool mayInterrupt)
        {
            if (!enabled || !armed || pool == null || reading == null) return new StaminaNoticeDecision(StaminaNoticeStep.Idle, null);
            DateTimeOffset due = DueAt(pool, reading, lead);
            if (now < due) return new StaminaNoticeDecision(StaminaNoticeStep.Sleep, due);
            return new StaminaNoticeDecision(mayInterrupt ? StaminaNoticeStep.Show : StaminaNoticeStep.Wait, null);
        }
    }
}
