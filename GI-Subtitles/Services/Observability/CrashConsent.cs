using System;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Settings;

namespace GI_Subtitles.Services.Observability
{
    /// <summary>What a crash report may carry, by the text the player said yes to.</summary>
    public enum CrashReportLevel
    {
        Off = 0,
        /// <summary>Yes to the first text (2.7.0 and older): the error and the Windows version, nothing about the PC.</summary>
        ErrorsOnly = 1,
        /// <summary>Yes to the current text: also memory, cores, processor and graphics card, the reader and read times.</summary>
        WithPcFacts = 2,
    }

    /// <summary>
    /// The one owner of the crash-report consent. Every door (setup, the licence window, the privacy question, Help ›
    /// Privacy) answers through <see cref="Answer"/>, so a yes is always stamped with the text it was given to. A yes to
    /// the old text keeps sending what the old text said until the player answers the new question.
    /// </summary>
    public sealed class CrashConsent
    {
        /// <summary>Version of the consent text the app shows now. Raise it when what a report carries changes.</summary>
        public const int CurrentTextVersion = 2;

        /// <summary>Version of the crash-report row of the privacy question window (usage counts: Services/Usage/UsageConsent.cs).</summary>
        public const int CurrentQuestionVersion = 2;

        public const string EnabledKey = "CrashReportingEnabled";
        public const string TextVersionKey = "CrashReportingConsentVersion";
        public const string PromptShownKey = "CrashReportingPromptShown";
        public const string PromptShownAtKey = "CrashReportingPromptShownAtUnix";
        public const string QuestionVersionKey = "PrivacyQuestion.AskedVersion";
        /// <summary>The answer to text 2+ itself. Older versions write only <see cref="EnabledKey"/>, so a later tick there is no yes to PC facts.</summary>
        public const string PcFactsKey = "CrashReportingPcFacts";

        public static CrashConsent Default { get; } = new(ConfigSettingsStore.Instance);

        private readonly ISettingsStore _store;

        public CrashConsent(ISettingsStore store) => _store = store;

        public bool Enabled => _store.Get(EnabledKey, false);

        /// <summary>The text version the last answer was given to: 1 for an answer from before versions were kept.</summary>
        public int AnsweredTextVersion
        {
            get
            {
                int v = _store.Get(TextVersionKey, 0);
                if (v > 0) return v;
                return _store.Get(PromptShownKey, false) || Enabled ? 1 : 0;
            }
        }

        public CrashReportLevel Level => LevelFor(Enabled, AnsweredTextVersion, _store.Get(PcFactsKey, false));

        /// <summary>
        /// Setup's crash box. The first run ticks it only for a yes to the text beside it (an old yes is no yes to that);
        /// a rerun shows what is sent now and answers only a change.
        /// </summary>
        public bool SetupBoxTicked(bool rerun) => rerun ? Enabled : Level == CrashReportLevel.WithPcFacts;

        public static CrashReportLevel LevelFor(bool enabled, int textVersion, bool pcFactsGranted) =>
            !enabled ? CrashReportLevel.Off
            : textVersion >= CurrentTextVersion && pcFactsGranted ? CrashReportLevel.WithPcFacts
            : CrashReportLevel.ErrorsOnly;

        /// <summary>
        /// The privacy question is owed: never answered, or answered to an older text and not shown since. Asked once;
        /// closing it without an answer counts as shown.
        /// </summary>
        public bool QuestionOwed => Math.Max(_store.Get(QuestionVersionKey, 0), AnsweredTextVersion) < CurrentQuestionVersion;

        /// <summary>The player answered the current text (any door). Takes effect at once.</summary>
        public void Answer(bool send, string where)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _store.Set(EnabledKey, send);
            _store.Set(PcFactsKey, send);
            _store.Set(TextVersionKey, CurrentTextVersion);
            _store.Set(PromptShownKey, true);
            _store.Set(PromptShownAtKey, now);
            _store.Set(QuestionVersionKey, CurrentQuestionVersion);
            Logger.Log.Info($"Crash reports {(send ? "on" : "off")} ({where}, consent text v{CurrentTextVersion}).");
            if (ReferenceEquals(this, Default)) CrashReportingService.RefreshConsent();
        }

        /// <summary>The question was shown and closed without an answer: the old answer stands, it is not asked again.</summary>
        public void QuestionClosed()
        {
            _store.Set(QuestionVersionKey, CurrentQuestionVersion);
            Logger.Log.Info($"Privacy question closed without an answer; crash reports stay {Level}.");
        }
    }
}
