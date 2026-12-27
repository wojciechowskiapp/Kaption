using System;
using System.Globalization;
using System.Threading;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Settings;
using GI_Subtitles.Services.Usage;

namespace GI_Subtitles.Services.Diagnostics
{
    /// <summary>Where the PC check's two kinds of report go (Sentry in the app, a list in tests).</summary>
    public interface IPcReports
    {
        /// <summary>"Reading cannot keep up on this PC". True when it was sent (the player's consent allows it).</summary>
        bool CannotKeepUp(PcReason reason);

        /// <summary>The reader timed out even on the compatibility model: one event, never also an Error line.</summary>
        void RecoveryExhausted();
    }

    /// <summary>
    /// Does this PC keep up with the game's dialogue? Judged from real reads (<see cref="PcVerdicts"/>), remembered across
    /// starts, told once on Start and at most once a week in the tray, and summed up in app.log at the end of a session
    /// and every 30 minutes of a long one. The read path calls <see cref="RecordRead"/>, which writes one number; every
    /// <see cref="EvaluateEvery"/>th read the newest reads are judged.
    /// </summary>
    public sealed class PcCheck
    {
        public const string VerdictKey = "PcCheck.Verdict";
        public const string ReasonKey = "PcCheck.Reason";
        public const string DismissedKey = "PcCheck.Dismissed";
        public const string LastBalloonKey = "PcCheck.LastBalloonUtc";
        public const string LastReportKey = "PcCheck.LastReportUtc";

        /// <summary>Judging is a sort of 40 numbers: every tenth read, not every read.</summary>
        public const int EvaluateEvery = 10;

        public static readonly TimeSpan BalloonGap = TimeSpan.FromDays(7);

        /// <summary>One "cannot keep up" event a day per install keeps 300 players under Sentry's free 5,000 a month.</summary>
        public static readonly TimeSpan ReportGap = TimeSpan.FromDays(1);

        public static readonly TimeSpan SummaryEvery = TimeSpan.FromMinutes(30);

        // The start-up task, the reader build and the UI thread all reach it first: one instance, built once.
        private static readonly Lazy<PcCheck> _default = new(() => new PcCheck(ConfigSettingsStore.Instance,
            () => DateTimeOffset.UtcNow, () => SystemMemory.Read()?.AvailablePhysical, Observability.CrashReportingService.PcReports));

        /// <summary>The app's check, reporting to Sentry through the player's consent.</summary>
        public static PcCheck Default => _default.Value;

        private readonly ISettingsStore _store;
        private readonly Func<DateTimeOffset> _clock;
        private readonly Func<ulong?> _freeMemory;
        private readonly IPcReports _reports;
        private readonly object _gate = new();

        private int _sinceEvaluation;
        private DateTimeOffset _periodStartedAt;
        // This session's judgements: how many, how many slow or lagging, and the newest reason of each.
        private int _sessionReads, _judged, _slow, _lagging;
        private PcReason _slowReason, _lagReason;
        // Where the current run of slow judgements began, in ReadTimings.Written; -1 when the last one was not slow.
        private long _slowSince = -1;
        // The newest judgement at which that run had lasted long enough to tell the player, in the same count; -1 for none.
        private long _sustainedSlowAt = -1;
        private bool _exhaustedThisSession, _cannotKeepUpThisSession, _balloonThisRun, _exhaustedThisRun;
        private ReaderFacts _reader;
        private string _game;

        public PcCheck(ISettingsStore store, Func<DateTimeOffset> clock, Func<ulong?> freeMemory, IPcReports reports)
        {
            _store = store;
            _clock = clock;
            _freeMemory = freeMemory;
            _reports = reports;
            _periodStartedAt = clock();
        }

        /// <summary>The stored verdict, the dismissal or the reader changed: the Start line should look again.</summary>
        public event Action Changed;

        public ReadTimings Timings { get; } = new();

        /// <summary>The PC facts arrived (read at start, off the UI thread): the Start line may change.</summary>
        public void Refresh() => Changed?.Invoke();

        /// <summary>A reader is ready: its first reads are warm-ups, and the PC check judges it on its own reads.</summary>
        public void ReaderReady(ReaderFacts reader)
        {
            _reader = reader;
            PcSnapshot.SetReader(reader);
            lock (_gate)
            {
                Timings.ReaderBuilt(PcVerdicts.WarmUpReads);
                _slowSince = -1;
            }
            Logger.Log.Info($"Reader ready: provider {reader.Provider}, model {reader.Model}, warm-up {reader.WarmUpMs} ms.");
            // The Start line's advice depends on where the reader runs (graphics card or processor).
            Changed?.Invoke();
        }

        /// <summary>Subtitles were started: a new session begins, judged on its own reads.</summary>
        public void SessionStarted()
        {
            lock (_gate)
            {
                _game = _store.Get<string>("Game", null);
                Timings.StartPeriod();
                Timings.StartWindow();
                _periodStartedAt = _clock();
                ResetSessionLocked();
                _sinceEvaluation = 0;
            }
        }

        private void ResetSessionLocked()
        {
            _sessionReads = _judged = _slow = _lagging = 0;
            _slowReason = _lagReason = PcReason.None;
            _slowSince = _sustainedSlowAt = -1;
            _exhaustedThisSession = _cannotKeepUpThisSession = false;
        }

        /// <summary>A finished read. Says whether the tray should tell the player now.</summary>
        public bool RecordRead(double ms, bool gaveLine) => Timings.Record(ms, gaveLine) && AfterRecord();

        /// <summary>A read that hit the live-frame limit.</summary>
        public bool RecordTimeout(double limitMs)
        {
            Timings.RecordTimeout(limitMs);
            UsageCounters.Default.Add(UsageItems.ReaderTimeout);
            return AfterRecord();
        }

        private bool AfterRecord()
        {
            DateTimeOffset now = _clock();
            Interlocked.Increment(ref _sessionReads);
            if (now - _periodStartedAt >= SummaryEvery) WriteSummary("30 minutes");
            if (++_sinceEvaluation < EvaluateEvery) return false;
            _sinceEvaluation = 0;
            return Judge();
        }

        private bool Judge()
        {
            long written = Timings.Written;
            ReadSummary recent = Timings.Recent(PcVerdicts.WindowReads);
            ulong? free = recent.Reads >= PcVerdicts.MinReads && recent.MedianMs >= PcVerdicts.MayLagMedianMs ? _freeMemory() : null;
            if (PcVerdicts.FromReads(recent, free) is not { } verdict) return false;
            lock (_gate)
            {
                _judged++;
                if (verdict.Kind >= PcVerdictKind.MayLag) { _lagging++; _lagReason = verdict.Reason; }
                if (verdict.Kind != PcVerdictKind.CannotKeepUp)
                {
                    _slowSince = -1;
                    return false;
                }
                _slow++;
                _slowReason = verdict.Reason;
                if (_slowSince < 0) _slowSince = written - recent.Reads;
                // Told only once it lasted two full windows: a loading screen is shorter than that.
                if (written - _slowSince < PcVerdicts.SustainedReads) return false;
                _sustainedSlowAt = written;
                if (_cannotKeepUpThisSession) return false;
                _cannotKeepUpThisSession = true;
            }
            Logger.Log.Warn($"PC check: reading cannot keep up ({verdict.Reason}): median {recent.MedianMs:0} ms, " +
                            $"{recent.Timeouts} of {recent.Reads} reads timed out.");
            Store(verdict);
            if (!_exhaustedThisRun && DueSince(LastReportKey, ReportGap) && _reports.CannotKeepUp(verdict.Reason))
                _store.Set(LastReportKey, _clock().ToString("o", CultureInfo.InvariantCulture));
            return TakeBalloon();
        }

        private static readonly PcVerdict Exhausted = new(PcVerdictKind.CannotKeepUp, PcReason.RecoveryExhausted);

        /// <summary>
        /// Automatic recovery ran out (the processor with the compatibility model still times out). The Start line every
        /// time; once per run a Warn line, one report and maybe the tray. True when the tray should tell the player now.
        /// </summary>
        public bool RecoveryExhausted()
        {
            bool first;
            lock (_gate)
            {
                _exhaustedThisSession = true;
                first = !_exhaustedThisRun;
                _exhaustedThisRun = true;
            }
            Store(Exhausted);
            if (!first) return false;
            Logger.Log.Warn("OCR timed out repeatedly even on the CPU compatibility model; automatic runtime recovery is exhausted.");
            _reports.RecoveryExhausted();
            return TakeBalloon();
        }

        /// <summary>Subtitles stopped or the app is closing: the summary line, and what this session showed is kept.</summary>
        public void EndSession(string why)
        {
            WriteSummary(why);
            PcVerdict? keep;
            lock (_gate)
            {
                // Told and not fast for two full windows since: the advice stays, however long the fast part before was.
                bool endedSlow = _sustainedSlowAt >= 0 && Timings.Written - _sustainedSlowAt < PcVerdicts.SustainedReads;
                keep = _exhaustedThisSession ? Exhausted
                    : endedSlow ? new PcVerdict(PcVerdictKind.CannotKeepUp, _slowReason)
                    : PcVerdicts.FromSession(_sessionReads, _judged, _slow, _lagging, _slowReason, _lagReason);
                ResetSessionLocked();
            }
            // A session that read fast drops an older verdict and any spec hint; a slow one keeps its reason.
            if (keep is { } v) Store(v);
        }

        private void WriteSummary(string why)
        {
            ReadSummary s;
            lock (_gate)
            {
                s = Timings.Period();
                Timings.StartPeriod();
                _periodStartedAt = _clock();
            }
            if (s.Reads == 0) return;
            if (s.Reads >= PcVerdicts.MinReads) UsageCounters.Default.Add(UsageItems.ReadSpeed(s.MedianMs));
            ReaderFacts r = _reader;
            ulong? free = _freeMemory();
            Logger.Log.Info(string.Format(CultureInfo.InvariantCulture,
                "Reading summary ({0}): game {10}, {1} reads, median {2:0} ms, p90 {3:0} ms, longest {4:0} ms, {5} timeouts, " +
                "{6:0}% gave a line; provider {7}, model {8}, free memory {9} GB, Kaption's own heap {11} MB.",
                why, s.Reads, s.MedianMs, s.P90Ms, s.LongestMs, s.Timeouts, s.LineShare * 100,
                r?.Provider ?? "unknown", r?.Model ?? "unknown", free is { } f ? PcSnapshot.Gb(f) : "unknown",
                _game ?? "unknown", GC.GetTotalMemory(forceFullCollection: false) >> 20));
        }

        /// <summary>The newest median read, for a report's context (0 before any read).</summary>
        public double RecentMedianMs => Timings.Recent(PcVerdicts.WindowReads).MedianMs;

        /// <summary>The measured verdict kept from earlier sessions, or null when this PC was never judged.</summary>
        public PcVerdict? Stored =>
            Enum.TryParse(_store.Get<string>(VerdictKey, null), out PcVerdictKind kind) &&
            Enum.TryParse(_store.Get<string>(ReasonKey, null) ?? nameof(PcReason.None), out PcReason reason)
                ? new PcVerdict(kind, reason) : null;

        /// <summary>What Start says: the measured verdict, else a mild hint from the specs; null when nothing is said.</summary>
        public PcVerdict? StartVerdict(PcSnapshot specs)
        {
            PcVerdict v = Stored ?? (specs != null ? PcVerdicts.FromSpecs(specs.TotalMemoryBytes, specs.LogicalCores, specs.HasUsableGpu) : PcVerdict.Fine);
            if (v.Kind == PcVerdictKind.Fine) return null;
            return string.Equals(_store.Get<string>(DismissedKey, null), v.Reason.ToString(), StringComparison.Ordinal) ? null : v;
        }

        /// <summary>The player closed the line: it stays closed until the reason changes.</summary>
        public void Dismiss(PcReason reason)
        {
            _store.Set(DismissedKey, reason.ToString());
            Logger.Log.Info($"PC check line closed ({reason}).");
            Changed?.Invoke();
        }

        private void Store(PcVerdict v)
        {
            // Unchanged: nothing to write (the exhausted path reaches this on every escalation).
            if (Stored == v) return;
            _store.Set(VerdictKey, v.Kind.ToString());
            _store.Set(ReasonKey, v.Reason.ToString());
            // Fine again: a later slow spell is news, even for the same reason.
            if (v.Kind == PcVerdictKind.Fine) _store.Set<string>(DismissedKey, null);
            Logger.Log.Info($"PC check: {v.Kind} ({v.Reason}).");
            Changed?.Invoke();
        }

        /// <summary>One tray notice per run and at most one a week (the week counts from a notice that showed).</summary>
        private bool TakeBalloon()
        {
            lock (_gate)
            {
                if (_balloonThisRun || !DueSince(LastBalloonKey, BalloonGap)) return false;
                _balloonThisRun = true;
                return true;
            }
        }

        /// <summary>The tray really showed the notice: the week starts now.</summary>
        public void BalloonShown(PcReason reason)
        {
            _store.Set(LastBalloonKey, _clock().ToString("o", CultureInfo.InvariantCulture));
            UsageCounters.Default.Add(UsageItems.SlowPcCannotKeepUp);
            Logger.Log.Info($"PC check: tray notice shown ({reason}).");
        }

        private bool DueSince(string key, TimeSpan gap) =>
            !DateTimeOffset.TryParse(_store.Get<string>(key, null), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var last)
            || _clock() - last >= gap;
    }
}
