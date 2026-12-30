using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Stamina;
using GI_Subtitles.Services.Today;

namespace GI_Subtitles.Services.Notices
{
    public static class DayNoticeSettings
    {
        public const string EnabledKey = "DayNotice.Enabled";
        public const string LastDayKey = "DayNotice.LastDay";
        public const string DelaySecondsKey = "DayNotice.DelaySeconds";
        public const string RetrySecondsKey = "DayNotice.RetrySeconds";

        public const int DefaultDelaySeconds = 20, MinDelaySeconds = 5, MaxDelaySeconds = 600;
        public const int DefaultRetrySeconds = 60, MinRetrySeconds = 15, MaxRetrySeconds = 3600;

        // Raised on the thread that changed the setting.
        public static event Action Changed;

        public static bool Enabled
        {
            get => Config.Get(EnabledKey, true);
            set
            {
                if (Config.Get(EnabledKey, true) == value && Config.Has(EnabledKey)) return;
                Config.Set(EnabledKey, value);
                Changed?.Invoke();
            }
        }

        public static string LastDay
        {
            get => Config.Get<string>(LastDayKey, null);
            set => Config.Set(LastDayKey, value);
        }

        // Wait for the tray icon and initial pack sync before checking notices.
        public static TimeSpan Delay =>
            TimeSpan.FromSeconds(Math.Clamp(Config.Get(DelaySecondsKey, DefaultDelaySeconds), MinDelaySeconds, MaxDelaySeconds));

        public static TimeSpan Retry =>
            TimeSpan.FromSeconds(Math.Clamp(Config.Get(RetrySecondsKey, DefaultRetrySeconds), MinRetrySeconds, MaxRetrySeconds));
    }

    public enum DayNoticeStep
    {
        Idle,
        /// <summary>This start already had its notice; the next start, or the next game day, may bring this one.</summary>
        StartSpent,
        /// <summary>Another notice goes first, subtitles run, a game is in front or Windows says not now: ask again shortly.</summary>
        Wait,
        Show,
    }

    // Record the game day only after Windows accepts the balloon. Allow at most one notice per start.
    public static class DayNoticeRule
    {
        public static DayNoticeStep Next(bool enabled, string lastDay, string dayKey, string startSpentOn, bool otherWaits, bool mayInterrupt)
        {
            if (!enabled || string.IsNullOrEmpty(dayKey)) return DayNoticeStep.Idle;
            // Compare yyyy-MM-dd keys in order so a clock rollback cannot repeat an earlier notice.
            if (!string.IsNullOrEmpty(lastDay) && string.CompareOrdinal(dayKey, lastDay) <= 0) return DayNoticeStep.Idle;
            if (!string.IsNullOrEmpty(startSpentOn) && string.CompareOrdinal(dayKey, startSpentOn) <= 0) return DayNoticeStep.StartSpent;
            return otherWaits || !mayInterrupt ? DayNoticeStep.Wait : DayNoticeStep.Show;
        }
    }

    public sealed record DayNoticeSection(string Game, string GameName, IReadOnlyList<string> Lines, bool HasCard);

    public sealed record DayNoticeText(string Title, string Body, bool OpensCard);

    public static class DayNoticeContent
    {
        // Recent stamina readings indicate which other games the player uses with Kaption.
        public static readonly TimeSpan RecentlyPlayed = TimeSpan.FromDays(14);

        public const int MaxSeries = 3;
        public const int MaxNamesPerSeries = 3;

        // Format dates and times in the app language even if Windows uses another language.
        public static CultureInfo CultureFor(string uiLanguage) =>
            CultureInfo.GetCultureInfo(string.Equals(uiLanguage, "pl-PL", StringComparison.OrdinalIgnoreCase) ? "pl-PL" : "en-US");

        public static IReadOnlyList<GameManifest> Games(IReadOnlyList<GameManifest> listed, string selectedWireId,
            Func<string, DateTimeOffset?> lastRead, DateTimeOffset now)
        {
            var games = new List<GameManifest>();
            foreach (GameManifest g in listed ?? Array.Empty<GameManifest>())
            {
                if (g == null) continue;
                bool selected = string.Equals(g.Id, selectedWireId, StringComparison.OrdinalIgnoreCase);
                DateTimeOffset? read = selected ? null : lastRead?.Invoke(g.Id);
                if (selected) games.Insert(0, g);
                else if (read is DateTimeOffset at && at <= now && now - at <= RecentlyPlayed) games.Add(g);
            }
            return games;
        }

        // Prefer the player's showcase characters. Otherwise list today's available talent books.
        public static string Books(FarmCardModel farm, Func<string, string, string> l, CultureInfo culture)
        {
            if (farm == null) return null;
            if (farm.Player == FarmPlayerState.Rows && farm.Rows.Count > 0)
            {
                var parts = new List<string>();
                foreach (FarmBook book in farm.Books.Where(b => b.Mine > 0).Take(MaxSeries))
                {
                    var names = farm.Rows.Where(r => r.Steps.Any(s => string.Equals(s.Series, book.Series, StringComparison.Ordinal)))
                        .Select(r => r.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).ToList();
                    if (names.Count == 0) continue;
                    string shown = string.Join(", ", names.Take(MaxNamesPerSeries));
                    if (names.Count > MaxNamesPerSeries) shown += " +" + (names.Count - MaxNamesPerSeries).ToString(culture);
                    parts.Add(string.Format(culture, l("DayNotice_Books_Series_Format", "{0} ({1})"), book.Series, shown));
                }
                if (parts.Count > 0)
                {
                    string line = string.Format(culture, l("DayNotice_Books_Mine", "Books for your characters: {0}."), string.Join(", ", parts));
                    return farm.MoreRows > 0
                        ? line + " " + string.Format(culture, l("DayNotice_Books_More", "Plus {0} more."), farm.MoreRows)
                        : line;
                }
            }
            if (farm.IsSunday) return l("DayNotice_Books_Sunday", "Sunday: every talent book Domain is open.");
            var series = farm.Books.Select(b => b.Series).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToList();
            if (series.Count == 0) return null;
            // Leave room for the UID prompt. Summarize extra series as +N
            // and keep the full list on the card.
            string hint = farm.Player == FarmPlayerState.NoUid ? " " + l("DayNotice_Books_AddUid", "Save your UID in Kaption to see who they are for.") : "";
            string Open(int named) => string.Format(culture, l("DayNotice_Books_Open", "Talent books open today: {0}."),
                string.Join(", ", series.Take(named)) + (named < series.Count ? " +" + (series.Count - named).ToString(culture) : "")) + hint;
            int fit = series.Count;
            while (fit > 1 && !DayNoticeBuilder.Fits(Open(fit))) fit--;
            // "+1" would take the room of the name it hides.
            if (fit == series.Count - 1 && fit > 1) fit--;
            return Open(fit);
        }

        // Mention only pools full by the end of this game day. Leave room for the book list.
        public static string Stamina(TodayStamina stamina, DateTimeOffset now, DateTimeOffset dayEnds,
            Func<string, string, string> l, CultureInfo culture)
        {
            if (stamina == null) return null;
            switch (stamina.State)
            {
                case TodayStaminaState.Full:
                    return string.Format(culture, l("DayNotice_Stamina_Full", "{0} filled {1}."), stamina.PoolName,
                        StaminaText.Moment(stamina.FullAt, now, l, culture));
                case TodayStaminaState.FullLongAgo:
                    // The reading is older than a fill from zero: the card says so too, without a moment it cannot know.
                    return string.Format(culture, l("DayNotice_Stamina_FullLongAgo", "{0}: at the cap for a while."), stamina.PoolName);
                default:
                    if (stamina.FullAt > dayEnds) return null;
                    return string.Format(culture, l("DayNotice_Stamina_FillsToday", "{0}: ~{1}/{2}, full {3}."),
                        stamina.PoolName, stamina.Value, stamina.Max, StaminaText.Moment(stamina.FullAt, now, l, culture));
            }
        }

        // Include events and banners ending before the next game day.
        public static string EndsToday(IReadOnlyList<TodayPeriod> ending, DateTimeOffset now, DateTimeOffset dayEnds,
            Func<string, string, string> l, CultureInfo culture)
        {
            var today = (ending ?? Array.Empty<TodayPeriod>())
                .Where(p => p != null && !string.IsNullOrWhiteSpace(p.Title) && p.EndsAt > now && p.EndsAt <= dayEnds)
                .Select(p => p.Title.Trim().TrimEnd('.')).Distinct(StringComparer.Ordinal).ToList();
            if (today.Count == 0) return null;
            string names = string.Join(", ", today.Take(MaxEndingToday));
            if (today.Count > MaxEndingToday) names += " +" + (today.Count - MaxEndingToday).ToString(culture);
            return string.Format(culture, l("DayNotice_Ends_Today", "Last day: {0}."), names);
        }

        public const int MaxEndingToday = 2;

        // Use local midnight when the game has no reset data.
        public static DateTimeOffset LocalDayEnds(DateTimeOffset now) => LocalDayEnds(now, TimeZoneInfo.Local);

        // Use the offset at midnight because daylight saving can change it.
        // If midnight repeats, the first one ends today.
        public static DateTimeOffset LocalDayEnds(DateTimeOffset now, TimeZoneInfo zone)
        {
            DateTime midnight = TimeZoneInfo.ConvertTime(now, zone).Date.AddDays(1);
            // The first of two is the one still on daylight time: the larger offset.
            TimeSpan offset = zone.IsAmbiguousTime(midnight) ? zone.GetAmbiguousTimeOffsets(midnight).Max() : zone.GetUtcOffset(midnight);
            return new DateTimeOffset(midnight, offset).ToUniversalTime();
        }

        // Open the promised card only if its game is still selected. Otherwise go to Start.
        public static bool ClickOpensCard(bool noticeOpensCard, string noticeGame, string selectedGame) =>
            noticeOpensCard && !string.IsNullOrEmpty(noticeGame) && string.Equals(noticeGame, selectedGame, StringComparison.Ordinal);

        public static DayNoticeSection Section(TodayCardModel model, GameManifest game, bool opensCard,
            Func<string, string, string> l, CultureInfo culture)
        {
            var lines = new List<string>();
            if (model != null)
            {
                DateTimeOffset dayEnds = model.Resets?.Daily ?? LocalDayEnds(model.Now);
                string books = Books(model.Farm, l, culture);
                if (books != null) lines.Add(books);
                string pool = Stamina(model.Stamina, model.Now, dayEnds, l, culture);
                if (pool != null) lines.Add(pool);
                string ends = EndsToday(model.Ending, model.Now, dayEnds, l, culture);
                if (ends != null) lines.Add(ends);
            }
            return new DayNoticeSection(game?.Id ?? "", game?.Name ?? "", lines, opensCard);
        }
    }

    public static class DayNoticeBuilder
    {
        /// <summary>NOTIFYICONDATA: szInfoTitle holds 63 characters and szInfo 255.</summary>
        public const int MaxTitle = 63, MaxBody = 255;

        // Windows 10 cut a 152-character toast after four lines of 32–39 characters and rejected a 41-character line.
        // Allow three characters below the longest observed width for proportional fonts.
        public const int ToastLines = 4, ToastLineChars = 36;

        public static int ToastLinesOf(string body)
        {
            if (string.IsNullOrEmpty(body)) return 0;
            int lines = 0;
            foreach (string paragraph in body.Split('\n'))
            {
                int used = 0;
                lines++;
                foreach (string word in paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    int need = used == 0 ? word.Length : used + 1 + word.Length;
                    if (need <= ToastLineChars) { used = need; continue; }
                    if (used > 0) lines++;
                    lines += (word.Length - 1) / ToastLineChars;
                    used = (word.Length - 1) % ToastLineChars + 1;
                }
            }
            return lines;
        }

        public static bool Fits(string body) => body.Length <= MaxBody && ToastLinesOf(body) <= ToastLines;

        public static DayNoticeText Build(IReadOnlyList<DayNoticeSection> sections, DayOfWeek weekday, Func<string, string, string> l, CultureInfo culture)
        {
            var said = (sections ?? Array.Empty<DayNoticeSection>())
                .Where(s => s != null && s.Lines != null)
                .Select(s => s with { Lines = s.Lines.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList() })
                .Where(s => s.Lines.Count > 0).ToList();
            if (said.Count == 0) return null;
            culture ??= CultureInfo.CurrentUICulture;
            string day = culture.DateTimeFormat.GetDayName(weekday);
            bool one = said.Count == 1;
            string title = one
                ? string.Format(culture, l("DayNotice_Title_Game", "{0} today, {1}"), said[0].GameName, day)
                : string.Format(culture, l("DayNotice_Title_Games", "Today in your games, {0}"), day);

            // Fit one sentence per game before adding a second.
            // Shorten only an oversized first sentence.
            var lines = said.Select(_ => new List<string>()).ToList();
            int depth = said.Max(s => s.Lines.Count);
            string lead = ClipToShare(one ? "" : said[0].GameName + ": ", said[0].Lines[0], ToastLines);
            for (int round = 0; round < depth; round++)
            for (int g = 0; g < said.Count; g++)
            {
                if (round >= said[g].Lines.Count) continue;
                string sentence = said[g].Lines[round];
                if (round == 0 && g == 0) sentence = lead;
                lines[g].Add(sentence);
                if (!Fits(Compose(said, lines, one))) lines[g].RemoveAt(lines[g].Count - 1);
            }
            // Only one game had room: it gets the notice of one game, its own title and no name before its lines.
            if (!one && lines.Count(x => x.Count > 0) == 1)
                return Build(new[] { said[lines.FindIndex(x => x.Count > 0)] }, weekday, l, culture);
            string body = Compose(said, lines, one);
            // A click opens a card only when the notice really speaks about a game that has one.
            bool opensCard = said.Where((s, g) => lines[g].Count > 0).Any(s => s.HasCard);
            return new DayNoticeText(Clip(title, MaxTitle), body, opensCard);
        }

        private static string Compose(IReadOnlyList<DayNoticeSection> said, IReadOnlyList<List<string>> lines, bool one)
        {
            var parts = new List<string>();
            for (int g = 0; g < said.Count; g++)
            {
                if (lines[g].Count == 0) continue;
                string text = string.Join(" ", lines[g]);
                parts.Add(one ? text : said[g].GameName + ": " + text);
            }
            return string.Join("\n", parts);
        }

        private static string ClipToShare(string prefix, string sentence, int share)
        {
            bool fits(string text) => prefix.Length + text.Length <= MaxBody && ToastLinesOf(prefix + text) <= share;
            if (fits(sentence)) return sentence;
            for (int cut = sentence.LastIndexOf(' '); cut > 0; cut = sentence.LastIndexOf(' ', cut - 1))
            {
                string kept = sentence.Substring(0, cut).TrimEnd(' ', ',', ';', ':', '(') + "…";
                if (kept.Length > 1 && fits(kept)) return kept;
            }
            return Clip(sentence, Math.Max(2, Math.Min(MaxBody, share * ToastLineChars) - prefix.Length));
        }

        private static string Clip(string text, int max) =>
            text.Length <= max ? text : text.Substring(0, max - 1).TrimEnd() + "…";
    }

    public enum StartNoticeKind
    {
        None,
        NewsCard,
        NewsTray,
        Day,
    }

    // Update news takes the one startup slot before daily notices.
    // Tray launches must not open a window.
    public static class StartNoticePlanner
    {
        public enum NewsTrayStep
        {
            Send,
            /// <summary>The player opened the window meanwhile and the card was on screen: it was this start's notice.</summary>
            CardSaidIt,
            NothingLeft,
        }

        public static NewsTrayStep NewsTray(bool cardPresented, int rowsLeft) =>
            cardPresented ? NewsTrayStep.CardSaidIt
            : rowsLeft <= 0 ? NewsTrayStep.NothingLeft
            : NewsTrayStep.Send;

        public static StartNoticeKind Pick(bool newsWaiting, bool windowShown, bool trayToldNews) =>
            !newsWaiting ? StartNoticeKind.Day
            : windowShown ? StartNoticeKind.NewsCard
            : trayToldNews ? StartNoticeKind.Day
            : StartNoticeKind.NewsTray;
    }
}
