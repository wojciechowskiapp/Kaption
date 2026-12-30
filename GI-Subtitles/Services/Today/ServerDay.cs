using System;
using System.Globalization;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Today
{
    public enum FarmServer
    {
        Europe,
        America,
        Asia,
    }

    // Match the site's game day using the manifest's fixed UTC offset and server reset hour.
    public readonly record struct ServerDay(DayOfWeek Weekday, DateTimeOffset Start, DateTimeOffset Reset)
    {
        private static GameResets Farm => GameRegistry.Current.Find(FarmCardSettings.GameId)?.Resets;

        /// <summary>The hour of Genshin's daily reset, server time.</summary>
        public static int ResetHour => Farm?.DailyHour ?? 0;

        /// <summary>The server's date of this game day ("2026-11-04"), the key for "once per server day".</summary>
        public string Key(FarmServer server) => Key(OffsetOf(server), ResetHour);

        public string Key(int offsetHours, int resetHour) =>
            Start.ToOffset(TimeSpan.FromHours(offsetHours)).AddHours(-resetHour).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        public static int OffsetOf(FarmServer server) => Farm?.Server(Id(server))?.UtcOffset ?? 0;

        /// <summary>"europe" / "america" / "asia" (Config FarmCardRegion); anything else is Europe.</summary>
        public static FarmServer Parse(string value) => value?.Trim().ToLowerInvariant() switch
        {
            "america" => FarmServer.America,
            "asia" => FarmServer.Asia,
            _ => FarmServer.Europe,
        };

        public static string Id(FarmServer server) => server.ToString().ToLowerInvariant();

        public static ServerDay At(DateTimeOffset now, FarmServer server) => At(now, OffsetOf(server), ResetHour);

        public static ServerDay At(DateTimeOffset now, int offsetHours) => At(now, offsetHours, ResetHour);

        public static ServerDay At(DateTimeOffset now, int offsetHours, int resetHour)
        {
            DateTime shifted = now.UtcDateTime.AddHours(offsetHours - resetHour);
            var start = new DateTimeOffset(shifted.Date.AddHours(resetHour - offsetHours), TimeSpan.Zero);
            return new ServerDay(shifted.DayOfWeek, start, start.AddDays(1));
        }

        public static ServerDay At(DateTimeOffset now, GameResets resets, GameResetServer server) =>
            At(now, server?.UtcOffset ?? 0, resets?.DailyHour ?? 0);

        // Sunday is zero. Before the weekly reset hour on reset day, today's reset is still ahead.
        public static DateTimeOffset NextWeekly(DateTimeOffset now, int offsetHours, int resetHour, int weeklyDay)
        {
            ServerDay day = At(now, offsetHours, resetHour);
            int ahead = (((weeklyDay - (int)day.Weekday) % 7) + 7) % 7;
            return day.Start.AddDays(ahead == 0 ? 7 : ahead);
        }
    }
}
