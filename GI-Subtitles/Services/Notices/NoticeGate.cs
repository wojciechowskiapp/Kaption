using System;
using System.Collections.Generic;
using System.Globalization;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Guess;

namespace GI_Subtitles.Services.Notices
{
    // Lower numbers take priority among automatic notices.
    // Direct responses to player actions bypass this gate.
    public enum NoticeKind
    {
        // Explain stopped subtitles to tray users once per sign-out.
        // This counts toward the daily limit but can exceed a positive cap.
        SignedOut = -1,
        /// <summary>"The new story is in Polish now": once per game version.</summary>
        StoryReady = 0,
        /// <summary>Someone passed the player on a guess board: once a day.</summary>
        GuessRank = 1,
        /// <summary>The stamina pool is nearly full: once per fill.</summary>
        StaminaNearlyFull = 2,
        /// <summary>"Kaption has been updated": the tray's one line on a start with Windows, once per release.</summary>
        KaptionNews = 3,
        /// <summary>The notice of the day: once per game day, after anything that waited longer.</summary>
        Today = 4,
        /// <summary>A change needs a restart and its dialog was held back while a game was in front: once per request.</summary>
        RestartToApply = 5,
        /// <summary>"How were the subtitles?" after a good session: once per question, after everything else.</summary>
        HowWasIt = 6,
        SubtitlePlace = 7,
    }

    public enum NoticeGateResult
    {
        Show,
        Disabled,
        KindShownToday,
        /// <summary>The whole app has sent its notices for today: this one stays on Start.</summary>
        CapReached,
        Translating,
        GameInFront,
        WindowsBusy,
        Outranked,
        /// <summary>Another notice has just shown; Windows shows one at a time.</summary>
        TooSoon,
    }

    public readonly record struct NoticeScreen(bool Translating, bool GameInFront, int Quns)
    {
        public static NoticeScreen Read(bool translating) =>
            new(translating, GuessNoticeGate.AnyGameInFront(), GuessNoticeGate.QueryNotificationState());
    }

    public interface INoticeLedger
    {
        int MaxPerDay { get; }
        TimeSpan Gap { get; }
        string Day { get; }
        int Count { get; }
        void Save(string day, int count);
    }

    public sealed class ConfigNoticeLedger : INoticeLedger
    {
        public int MaxPerDay => Math.Clamp(Config.Get(NoticeGate.MaxPerDayKey, NoticeGate.DefaultMaxPerDay), NoticeGate.MinMaxPerDay, NoticeGate.MaxMaxPerDay);
        public TimeSpan Gap => TimeSpan.FromSeconds(Math.Clamp(Config.Get(NoticeGate.GapSecondsKey, NoticeGate.DefaultGapSeconds), 0, NoticeGate.MaxGapSeconds));
        public string Day => Config.Get<string>(NoticeGate.DayKey, null);
        public int Count => Math.Max(0, Config.Get(NoticeGate.CountKey, 0));
        public void Save(string day, int count) =>
            Config.SetMany(new Dictionary<string, object> { [NoticeGate.DayKey] = day, [NoticeGate.CountKey] = count });
    }

    // All automatic notices share screen checks, a daily limit and a gap. Each kind keeps its own switch and frequency.
    // Blocked notices remain on their existing Start cards or strips.
    public sealed class NoticeGate
    {
        public const string MaxPerDayKey = "Notices.MaxPerDay";
        public const int DefaultMaxPerDay = 2, MinMaxPerDay = 0, MaxMaxPerDay = 20;
        /// <summary>Seconds between two notices, so the second does not replace the first on screen.</summary>
        public const string GapSecondsKey = "Notices.GapSeconds";
        public const int DefaultGapSeconds = 45, MaxGapSeconds = 600;
        // The count follows the local calendar day.
        public const string DayKey = "Notices.Day";
        public const string CountKey = "Notices.ShownToday";

        // Expire inactive requests so a closed or disabled notice cannot hold up the queue.
        public static readonly TimeSpan WaitingFor = TimeSpan.FromMinutes(5);

        private readonly INoticeLedger _ledger;
        private readonly object _lock = new();
        private readonly Dictionary<NoticeKind, DateTimeOffset> _waiting = new();
        private DateTimeOffset? _lastShown;

        public NoticeGate(INoticeLedger ledger) => _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));

        public static NoticeGate Default { get; } = new(new ConfigNoticeLedger());

        public static string DayOf(DateTimeOffset now) => now.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        public static NoticeGateResult Check(bool kindEnabled, bool kindShownToday, int shownToday, int maxPerDay, NoticeScreen screen,
            bool higherWaits, bool tooSoon)
        {
            if (!kindEnabled) return NoticeGateResult.Disabled;
            if (kindShownToday) return NoticeGateResult.KindShownToday;
            if (shownToday >= maxPerDay) return NoticeGateResult.CapReached;
            if (screen.Translating) return NoticeGateResult.Translating;
            if (screen.GameInFront) return NoticeGateResult.GameInFront;
            if (screen.Quns != GuessNoticeGate.QunsAcceptsNotifications) return NoticeGateResult.WindowsBusy;
            if (higherWaits) return NoticeGateResult.Outranked;
            if (tooSoon) return NoticeGateResult.TooSoon;
            return NoticeGateResult.Show;
        }

        public static bool IsWait(NoticeGateResult r) =>
            r is NoticeGateResult.Translating or NoticeGateResult.GameInFront or NoticeGateResult.WindowsBusy
                or NoticeGateResult.Outranked or NoticeGateResult.TooSoon;

        // Keep priority while waiting. Call Shown only after a balloon goes out.
        public NoticeGateResult Ask(NoticeKind kind, bool kindEnabled, bool kindShownToday, DateTimeOffset now, Func<NoticeScreen> screen)
        {
            lock (_lock)
            {
                int shown = ShownTodayLocked(now);
                int max = _ledger.MaxPerDay;
                if (kind == NoticeKind.SignedOut && max > 0) max = int.MaxValue;   // zero is the player's own "send none"
                bool needsScreen = kindEnabled && !kindShownToday && shown < max;
                NoticeScreen s = needsScreen && screen != null ? screen() : new NoticeScreen(false, false, GuessNoticeGate.QunsAcceptsNotifications);
                bool tooSoon = _lastShown is DateTimeOffset last && now >= last && now - last < _ledger.Gap;
                var result = Check(kindEnabled, kindShownToday, shown, max, s, HigherWaitsLocked(kind, now), tooSoon);
                if (IsWait(result)) _waiting[kind] = now;
                else _waiting.Remove(kind);
                return result;
            }
        }

        /// <summary>The notice was shown: it counts toward today, and the next one waits out the gap.</summary>
        public void Shown(NoticeKind kind, DateTimeOffset now)
        {
            lock (_lock)
            {
                _ledger.Save(DayOf(now), ShownTodayLocked(now) + 1);
                _lastShown = now;
                _waiting.Remove(kind);
            }
        }

        public void Withdraw(NoticeKind kind)
        {
            lock (_lock) _waiting.Remove(kind);
        }

        public int ShownToday(DateTimeOffset now)
        {
            lock (_lock) return ShownTodayLocked(now);
        }

        public bool IsWaiting(NoticeKind kind, DateTimeOffset now)
        {
            lock (_lock) return _waiting.TryGetValue(kind, out var at) && StillWaits(at, now);
        }

        private int ShownTodayLocked(DateTimeOffset now) =>
            string.Equals(_ledger.Day, DayOf(now), StringComparison.Ordinal) ? _ledger.Count : 0;

        private bool HigherWaitsLocked(NoticeKind kind, DateTimeOffset now)
        {
            foreach (var (other, at) in _waiting)
                if (other < kind && StillWaits(at, now)) return true;
            return false;
        }

        private static bool StillWaits(DateTimeOffset askedAt, DateTimeOffset now) => now >= askedAt && now - askedAt < WaitingFor;
    }
}
