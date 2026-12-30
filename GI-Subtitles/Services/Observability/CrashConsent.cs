using System;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Settings;

namespace GI_Subtitles.Services.Observability
{
    /// <summary>What a crash report may carry, by the text the player said yes to.</summary>
    public enum CrashReportLevel
    {
        Off = 0,
        /// <summary>Text 1 covers only the error and Windows version.</summary>
        ErrorsOnly = 1,
        /// <summary>Text 2 adds memory, cores, CPU, GPU, reader and read times.</summary>
        WithPcFacts = 2,
        /// <summary>Text 3 also allows one account-linked report per run.</summary>
        WithRunReports = 3,
    }

    /// <summary>
    /// Record which text the player accepted.
    /// Earlier consent keeps its original scope until they answer again.
    /// </summary>
    public sealed class CrashConsent
    {
        /// <summary>Version of the consent text the app shows now. Raise it when what a report carries changes.</summary>
        public const int CurrentTextVersion = 3;

        private const int PcFactsTextVersion = 2;

        public const int CurrentQuestionVersion = 3;

        public const string EnabledKey = "CrashReportingEnabled";
        public const string TextVersionKey = "CrashReportingConsentVersion";
        public const string PromptShownKey = "CrashReportingPromptShown";
        public const string PromptShownAtKey = "CrashReportingPromptShownAtUnix";
        public const string QuestionVersionKey = "PrivacyQuestion.AskedVersion";
        /// <summary>
        /// Older clients write only EnabledKey. That flag alone cannot authorize PC details.
        /// </summary>
        public const string PcFactsKey = "CrashReportingPcFacts";

        public static CrashConsent Default { get; } = new(ConfigSettingsStore.Instance);

        private readonly ISettingsStore _store;

        public CrashConsent(ISettingsStore store) => _store = store;

        public bool Enabled => _store.Get(EnabledKey, false);

        /// <summary>Answers predating version tracking count as text 1.</summary>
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
        /// First setup requires consent to the displayed text.
        /// Later setup runs save only an explicit change.
        /// </summary>
        public bool SetupBoxTicked(bool rerun) => rerun ? Enabled : Level == CrashReportLevel.WithRunReports;

        public static CrashReportLevel LevelFor(bool enabled, int textVersion, bool pcFactsGranted) =>
            !enabled ? CrashReportLevel.Off
            : textVersion < PcFactsTextVersion || !pcFactsGranted ? CrashReportLevel.ErrorsOnly
            : textVersion < CurrentTextVersion ? CrashReportLevel.WithPcFacts
            : CrashReportLevel.WithRunReports;

        /// <summary>Closing the question counts as shown, even without an answer.</summary>
        public bool QuestionOwed => Math.Max(_store.Get(QuestionVersionKey, 0), AnsweredTextVersion) < CurrentQuestionVersion;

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
