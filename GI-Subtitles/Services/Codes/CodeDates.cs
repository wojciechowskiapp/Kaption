using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Services.Codes
{
    // Date templates use {0} for the date or countdown. Days uses the one/few/many plural forms.
    public sealed record CodeDateWords(string Added, string Listed, string Until, string NoEnd, string EndsIn, string Days)
    {
        public static readonly CodeDateWords English = new("Added {0}", "On the list since {0}", "valid until {0}",
            "no end date announced", "Ends in {0}", "{0} day|{0} days|{0} days");
    }

    // Match the site's two-day windows for new and expiring codes.
    // The initial list never counts as new.
    public static class CodeDates
    {
        public static readonly TimeSpan FreshFor = TimeSpan.FromHours(48);
        public static readonly TimeSpan EndsSoonWithin = TimeSpan.FromHours(48);
        public static readonly TimeSpan FirstCheckWindow = TimeSpan.FromHours(1);

        // Fall back to the earliest observed code when the server omits listedSince.
        public static DateTimeOffset? ListStart(RedeemCodeList list)
        {
            if (list == null) return null;
            if (list.ListedSince.HasValue) return list.ListedSince;
            var seen = list.Active.Where(c => c.FirstSeen.HasValue).Select(c => c.FirstSeen.Value).ToList();
            return seen.Count > 0 ? seen.Min() : null;
        }

        // Codes present at the first check may predate the list.
        public static bool FromFirstCheck(RedeemCode code, DateTimeOffset? since) =>
            since.HasValue && code?.FirstSeen is DateTimeOffset seen && seen - since.Value < FirstCheckWindow;

        public static bool IsNew(RedeemCode code, DateTimeOffset now, DateTimeOffset? since) =>
            code?.FirstSeen is DateTimeOffset seen && seen <= now && now - seen < FreshFor && !FromFirstCheck(code, since);

        public static bool EndsSoon(RedeemCode code, DateTimeOffset now) =>
            code?.ExpiresAt is DateTimeOffset end && end > now && end - now <= EndsSoonWithin;

        /// <summary>Ending-soon codes first (the soonest end first), then the newest first, the code as the tie-break.</summary>
        public static IReadOnlyList<RedeemCode> Order(IEnumerable<RedeemCode> active, DateTimeOffset now) =>
            (active ?? Enumerable.Empty<RedeemCode>())
                .OrderBy(c => EndsSoon(c, now) ? 0 : 1)
                .ThenBy(c => EndsSoon(c, now) ? c.ExpiresAt.Value.UtcTicks : -(c.FirstSeen ?? DateTimeOffset.MinValue).UtcTicks)
                .ThenBy(c => c.Code, StringComparer.Ordinal)
                .ToList();

        public static string Day(DateTimeOffset at, DateTimeOffset now, CultureInfo culture, TimeZoneInfo zone)
        {
            DateTimeOffset local = TimeZoneInfo.ConvertTime(at, zone ?? TimeZoneInfo.Local);
            bool sameYear = local.Year == TimeZoneInfo.ConvertTime(now, zone ?? TimeZoneInfo.Local).Year;
            return local.ToString(sameYear ? "d MMMM" : "d MMMM yyyy", culture);
        }

        public static string DayTime(DateTimeOffset at, DateTimeOffset now, CultureInfo culture, TimeZoneInfo zone) =>
            $"{Day(at, now, culture, zone)}, {TimeZoneInfo.ConvertTime(at, zone ?? TimeZoneInfo.Local).ToString("t", culture)}";

        // Round hours down to avoid overstating time, then minutes up so a live code never shows zero.
        public static string Countdown(TimeSpan left, CodeDateWords words, CultureInfo culture)
        {
            if (left < TimeSpan.FromHours(1)) return $"{Math.Max(1, (long)Math.Ceiling(left.TotalMinutes))} min";
            long hours = (long)Math.Floor(left.TotalHours);
            long d = hours / 24, h = hours % 24;
            if (d == 0) return $"{h} h";
            string days = Plural.Format((words ?? CodeDateWords.English).Days, d, culture);
            return h > 0 ? $"{days} {h} h" : days;
        }

        public static string EndsIn(RedeemCode code, DateTimeOffset now, CodeDateWords words, CultureInfo culture) =>
            EndsSoon(code, now)
                ? string.Format(culture, (words ?? CodeDateWords.English).EndsIn, Countdown(code.ExpiresAt.Value - now, words, culture))
                : null;

        // Never infer an unannounced expiry date.
        public static string Line(RedeemCode code, DateTimeOffset now, DateTimeOffset? since, CodeDateWords words, CultureInfo culture,
                                  TimeZoneInfo zone = null)
        {
            if (code == null) return string.Empty;
            words ??= CodeDateWords.English;
            culture ??= CultureInfo.CurrentUICulture;
            var parts = new List<string>(2);
            if (code.FirstSeen is DateTimeOffset seen)
                parts.Add(string.Format(culture, FromFirstCheck(code, since) ? words.Listed : words.Added, Day(seen, now, culture, zone)));
            parts.Add(code.ExpiresAt is DateTimeOffset end
                ? string.Format(culture, words.Until, DayTime(end, now, culture, zone))
                : words.NoEnd);
            return string.Join(CodesCardModel.RewardSeparator, parts);
        }

        public static DateTimeOffset? NextChange(RedeemCode code, DateTimeOffset now, DateTimeOffset? since)
        {
            if (code == null) return null;
            DateTimeOffset? next = null;
            void Take(DateTimeOffset at) { if (at > now && (next == null || at < next)) next = at; }
            if (IsNew(code, now, since)) Take(code.FirstSeen.Value + FreshFor);
            // A clock set back leaves a first-seen time ahead of it: the code turns new when the clock gets there.
            else if (code.FirstSeen is DateTimeOffset seen && seen > now && !FromFirstCheck(code, since)) Take(seen);
            if (code.ExpiresAt is DateTimeOffset end && end > now)
            {
                if (EndsSoon(code, now))
                {
                    // The hour changes one tick past the boundary.
                    // Rounded-up minutes change exactly at the boundary.
                    TimeSpan left = end - now;
                    long wait;
                    if (left >= TimeSpan.FromHours(1)) wait = left.Ticks % TimeSpan.TicksPerHour + 1;
                    else
                    {
                        long into = left.Ticks % TimeSpan.TicksPerMinute;
                        wait = into == 0 ? TimeSpan.TicksPerMinute : into;
                    }
                    Take(now + TimeSpan.FromTicks(wait));
                }
                else Take(end - EndsSoonWithin);
            }
            return next;
        }
    }
}
