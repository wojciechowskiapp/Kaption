using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Codes
{
    public enum CodesCardHidden
    {
        None,
        NoCodesPage,
        NotRead,
        /// <summary>The codes worker never checked the game: an empty list would say nothing, so the card says nothing.</summary>
        NeverChecked,
        NoActive,
        // Stale lists may contain expired codes.
        Stale,
    }

    public sealed record CodesCardRow(string Code, string Rewards, string RedeemUrl, string Dates = "", bool IsNew = false, string EndsIn = null);

    public sealed class CodesCardView
    {
        public static CodesCardView Hidden(CodesCardHidden why) => new() { HiddenBecause = why };

        public CodesCardHidden HiddenBecause { get; init; }
        public bool Visible => HiddenBecause == CodesCardHidden.None;
        public string Game { get; init; }
        public string GameName { get; init; }
        public IReadOnlyList<CodesCardRow> Rows { get; init; } = Array.Empty<CodesCardRow>();
        public int ActiveCount { get; init; }
        public int MoreCount => Math.Max(0, ActiveCount - Rows.Count);
        public string AllCodesUrl { get; init; }
        /// <summary>The in-game menu path for games without a redeem page; null otherwise.</summary>
        public IReadOnlyList<string> InGamePath { get; init; }
        public string InGameUnlock { get; init; }
    }

    public static class CodesCardModel
    {
        // Keep only the three most urgent or newest codes on the card. The website has the full list.
        public const int MaxShown = 3;
        public const string RewardSeparator = " · ";

        public static CodesCardView Build(GameManifest game, RedeemCodeList list, DateTimeOffset? readAt, DateTimeOffset now,
                                          TimeSpan staleAfter, string uiLanguage, CultureInfo culture, int cap = MaxShown,
                                          CodeDateWords words = null, TimeZoneInfo zone = null)
        {
            if (!CodesLinks.HasCodesPage(game)) return CodesCardView.Hidden(CodesCardHidden.NoCodesPage);
            if (list == null || readAt == null || !string.Equals(list.Game, game.Id, StringComparison.Ordinal))
                return CodesCardView.Hidden(CodesCardHidden.NotRead);
            if (!list.Checked) return CodesCardView.Hidden(CodesCardHidden.NeverChecked);
            if (now - readAt.Value > staleAfter) return CodesCardView.Hidden(CodesCardHidden.Stale);
            var active = list.ActiveAt(now);
            if (active.Count == 0) return CodesCardView.Hidden(CodesCardHidden.NoActive);

            culture ??= CultureInfo.CurrentUICulture;
            DateTimeOffset? since = CodeDates.ListStart(list);
            return new CodesCardView
            {
                Game = game.Id,
                GameName = game.Name,
                Rows = CodeDates.Order(active, now).Take(Math.Max(1, cap)).Select(c => new CodesCardRow(c.Code, RewardLine(c.Rewards, culture),
                    CodesLinks.RedeemUrl(game, c.Code), CodeDates.Line(c, now, since, words, culture, zone), CodeDates.IsNew(c, now, since),
                    CodeDates.EndsIn(c, now, words, culture))).ToList(),
                ActiveCount = active.Count,
                AllCodesUrl = CodesLinks.AllCodesUrl(game, uiLanguage),
                InGamePath = CodesLinks.InGamePath(game),
                InGameUnlock = CodesLinks.InGameUnlock(game),
            };
        }

        /// <summary>The card's timer fires this long after a deadline, so the rebuild lands safely past it.</summary>
        public static readonly TimeSpan DeadlineSlack = TimeSpan.FromSeconds(1);
        public static readonly TimeSpan MaxWait = TimeSpan.FromHours(12);

        // Rebuild at the earliest expiry, label change or staleness
        // deadline, even without another fetch.
        public static DateTimeOffset? NextChangeAt(GameManifest game, RedeemCodeList list, DateTimeOffset? readAt, DateTimeOffset now,
                                                   TimeSpan staleAfter, int cap = MaxShown)
        {
            if (!Build(game, list, readAt, now, staleAfter, null, CultureInfo.InvariantCulture).Visible) return null;
            DateTimeOffset next = readAt.Value + staleAfter;
            DateTimeOffset? since = CodeDates.ListStart(list);
            var active = list.ActiveAt(now);
            var shown = new HashSet<string>(CodeDates.Order(active, now).Take(Math.Max(1, cap)).Select(c => c.Code), StringComparer.Ordinal);
            foreach (var code in active)
            {
                // An expiry changes the count and the rows whichever code it is.
                if (code.ExpiresAt is DateTimeOffset at && at < next) next = at;
                if (shown.Contains(code.Code))
                {
                    if (CodeDates.NextChange(code, now, since) is DateTimeOffset moves && moves < next) next = moves;
                }
                else if (code.ExpiresAt is DateTimeOffset end && end - CodeDates.EndsSoonWithin > now && end - CodeDates.EndsSoonWithin < next)
                {
                    // A code past the cap changes nothing on screen until it starts ending soon and moves up into view.
                    next = end - CodeDates.EndsSoonWithin;
                }
            }
            return next;
        }

        public static TimeSpan WaitUntil(DateTimeOffset deadline, DateTimeOffset now)
        {
            TimeSpan wait = deadline - now;
            if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
            wait += DeadlineSlack;
            return wait > MaxWait ? MaxWait : wait;
        }

        // Localize quantities but keep reward names as written in the game.
        public static string RewardLine(IReadOnlyList<CodeReward> rewards, CultureInfo culture) =>
            rewards == null || rewards.Count == 0 ? string.Empty
            : string.Join(RewardSeparator, rewards.Select(r => $"{r.Name} ×{r.Count.ToString("N0", culture)}"));
    }
}
