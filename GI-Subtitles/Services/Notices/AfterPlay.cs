using System;
using System.Globalization;
using GI_Subtitles.Core.Settings;
using GI_Subtitles.Services.Usage;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Notices
{
    /// <summary>What Kaption would like to ask a player who has just played with subtitles.</summary>
    public enum AfterPlayQuestion
    {
        None,
        /// <summary>How the subtitles were, in their own words.</summary>
        Feedback,
        /// <summary>Whether usage may be counted, for a player who left it off in setup, before seeing Kaption work.</summary>
        UsageCounts,
    }

    /// <summary>
    /// One question after a good session, never two at once. A note is asked for after the first one, and again no sooner
    /// than <see cref="SessionsBetween"/> sessions and <see cref="DaysBetween"/> days later, until the player says "don't ask
    /// again". Usage counts are asked about once more, ever, and never of a player who switched them off by hand.
    /// A question left without an answer until the next session makes room, so neither can hold the other back for good.
    /// Start shows the question; the tray says it at most once per question, through <see cref="NoticeGate"/>.
    /// </summary>
    public sealed class AfterPlay
    {
        /// <summary>Fewer lines say too little about how the subtitles were.</summary>
        public const int LinesOfASession = 20;
        public const int SessionsBetween = 10, DaysBetween = 14;
        /// <summary>Subtitles switched off and on again within this time are the same sitting.</summary>
        public static readonly TimeSpan OneSitting = TimeSpan.FromHours(2);

        public const string SessionsKey = "AfterPlay.Sessions", SessionAtKey = "AfterPlay.LastSessionAt", OwedKey = "AfterPlay.Question",
            NoticeSentKey = "AfterPlay.NoticeSent", AskedAtSessionKey = "AfterPlay.FeedbackAskedAtSession", AskedAtKey = "AfterPlay.FeedbackAskedAt",
            NoFeedbackKey = "AfterPlay.NoFeedbackQuestions";

        public static AfterPlay Default { get; } = new(ConfigSettingsStore.Instance, () => UsageConsent.Default, () => DateTimeOffset.UtcNow);

        private readonly ISettingsStore _store;
        private readonly Func<UsageConsent> _usage;
        private readonly Func<DateTimeOffset> _now;

        public AfterPlay(ISettingsStore store, Func<UsageConsent> usage, Func<DateTimeOffset> now)
        {
            _store = store;
            _usage = usage;
            _now = now;
        }

        /// <summary>A question came or went.</summary>
        public event Action Changed;

        /// <summary>The question that waits for an answer.</summary>
        public AfterPlayQuestion Question =>
            !Enum.TryParse(_store.Get<string>(OwedKey, null), out AfterPlayQuestion owed) ? AfterPlayQuestion.None
            : owed == AfterPlayQuestion.UsageCounts && !_usage().MayAskAgain ? AfterPlayQuestion.None // answered in Help › Privacy meanwhile
            : owed == AfterPlayQuestion.Feedback && _store.Get(NoFeedbackKey, false) ? AfterPlayQuestion.None
            : owed;

        /// <summary>The tray has not mentioned the waiting question yet. Only a note is worth a notice.</summary>
        public bool NoticeOwed => Question == AfterPlayQuestion.Feedback && !_store.Get(NoticeSentKey, false);

        /// <summary>Subtitles stopped after showing this many new lines.</summary>
        public void SessionEnded(int lines)
        {
            if (lines < LinesOfASession) return;
            DateTimeOffset now = _now();
            bool sameSitting = Since(SessionAtKey, now) < OneSitting;
            _ = Since(AskedAtKey, now); // a clock set back is noticed here for both
            _store.Set(SessionAtKey, Write(now));
            if (sameSitting) return;
            int sessions = _store.Get(SessionsKey, 0) + 1;
            _store.Set(SessionsKey, sessions);

            bool newRound = RoundIsOver(sessions, now);
            if (newRound)
            {
                if (Question == AfterPlayQuestion.UsageCounts) _usage().QuestionClosed(); // it stood on Start for a whole round: that was the once more
                FeedbackAsked(); // counted from the asking: most players never answer
            }

            AfterPlayQuestion next;
            if (newRound && !_store.Get(NoFeedbackKey, false)) next = AfterPlayQuestion.Feedback;
            else if (_usage().MayAskAgain && Question != AfterPlayQuestion.UsageCounts) next = AfterPlayQuestion.UsageCounts;
            else return;
            _store.Set(NoticeSentKey, false);
            _store.Set(OwedKey, next.ToString());
            Logger.Log.Info($"After play: a question waits on Start ({next}, session {sessions}).");
            Changed?.Invoke();
        }

        private bool RoundIsOver(int sessions, DateTimeOffset now) => Since(AskedAtKey, now) is not { } asked
            || (sessions - _store.Get(AskedAtSessionKey, 0) >= SessionsBetween && asked >= TimeSpan.FromDays(DaysBetween));

        /// <summary>
        /// How long ago it was, or null for never. A time to come means the clock was set back: it counts from now on, so the
        /// question neither comes early nor stays away for good.
        /// </summary>
        private TimeSpan? Since(string key, DateTimeOffset now)
        {
            if (Read(key) is not { } at) return null;
            if (at <= now) return now - at;
            _store.Set(key, Write(now));
            return TimeSpan.Zero;
        }

        public void NoticeSent() => _store.Set(NoticeSentKey, true);

        /// <summary>The player opened the note's window, or said "not now": the next time is some sessions away.</summary>
        public void FeedbackAnswered()
        {
            FeedbackAsked();
            if (Question != AfterPlayQuestion.Feedback) return; // from an old tray notice: another question may wait by now
            Close();
        }

        private void FeedbackAsked()
        {
            _store.Set(AskedAtSessionKey, _store.Get(SessionsKey, 0));
            _store.Set(AskedAtKey, Write(_now()));
        }

        /// <summary>"Don't ask again". Writing to us stays where it was.</summary>
        public void NoMoreFeedbackQuestions()
        {
            _store.Set(NoFeedbackKey, true);
            Logger.Log.Info("After play: no more questions about a note.");
            Changed?.Invoke();
        }

        /// <summary>Only an answer to this question: a click that comes when it is no longer asked changes nothing.</summary>
        public void AnswerUsageCounts(bool count)
        {
            if (Question != AfterPlayQuestion.UsageCounts) return;
            _usage().Answer(count, "after play");
            Close();
        }

        private void Close()
        {
            _store.Set(OwedKey, nameof(AfterPlayQuestion.None));
            Changed?.Invoke();
        }

        private DateTimeOffset? Read(string key) =>
            DateTimeOffset.TryParse(_store.Get<string>(key, null), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

        private static string Write(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }
}
