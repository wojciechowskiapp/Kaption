// ─────────────────────────────────────────────────────────────────────────────
//  CrashReportingService.cs
//  ---------------------------------------------------------------------------
//  Opt-in crash reporting through the official Sentry .NET SDK to the
//  kaption-desktop project on sentry.io, EU region (events are stored in
//  Frankfurt). Free Developer plan: 5,000 events a month, kept 30 days.
//  App versions before 2.5.8 sent to GlitchTip, which speaks the same wire
//  format; the switch was one DSN string.
//
//  Divergence from the SDK defaults (see StartSdk for the exact wiring):
//    * AutoSessionTracking = false — session tracking is usage analytics,
//      and a crash report is not a usage count (Services/Usage has those, with their own switch).
//    * TracesSampleRate = 0 — no performance tracing either, for the same
//      reason. Every event is an error, except the PC check's one warning a
//      day ("reading cannot keep up on this PC", PcCheck).
//
//  What this file actually does:
//    1. Initialize()      — reads consent + DSN from Config, calls SentrySdk.Init
//                            when the user opted in. No-op otherwise (never
//                            starts the SDK without explicit consent).
//    2. RefreshConsent()  — re-reads Config, starts or stops the SDK on the fly
//                            so toggling the Settings checkbox takes effect
//                            without a relaunch.
//    3. SetUserContext()  — keeps the activation id, which every report then
//                            carries so crashes from one install group. It is
//                            random, but our database links it to the device:
//                            not anonymous, and the consent text says so.
//                            Email is never sent.
//    4. ReportException() — SentrySdk.CaptureException with a context tag,
//                            plus a local [CRASH-REPORT:*] log line so evidence
//                            survives even if the SDK's HTTP path is unhappy.
//    5. Shutdown()        — SentrySdk.CloseAsync with a 2 s flush window.
//
//  Privacy invariants (the opt-in text promises these; CrashConsent owns it):
//    * Never ship email, Windows username, machine name, tokens, or file
//      paths beyond the file's name (ReportScrubber). A report that could not
//      be cleaned is dropped.
//    * Never ship request bodies, Config values, or screen images.
//    * SendDefaultPii is hard-coded false.
//    * PC facts (memory, cores, processor and graphics card names, the reader
//      and its read times) only for a yes to consent text v2 or newer; a yes
//      to the first text sends what that text said (AddPcFacts).
//    * User can flip the opt-in at any time; RefreshConsent() tears the
//      SDK down immediately.
//
//  Volume: Sentry's free plan takes 5,000 events a month for the whole org.
//  Error lines and reported exceptions share at most 20 a day (ReportBudget);
//  the PC check adds at most one warning a day per install and the
//  exhausted-recovery event once a run.
//
//  Threading: Sentry's SDK is thread-safe by design. Our wrapper uses `volatile`
//  on primitive flags and a single _initLock around the start/stop handshake.
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Reflection;
using System.Threading;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Logging;
using Sentry;

namespace GI_Subtitles.Services.Observability
{
    /// <summary>
    /// Process-wide, static access point for crash reporting. See file header
    /// for intended behaviour and the Sentry options we set.
    /// </summary>
    public static class CrashReportingService
    {
        // `volatile` guarantees writes from Initialize() are visible to the
        // exception-handler threads that read these fields. We don't need
        // lock-based synchronisation on reads because the worst case on a
        // race is a single duplicate log line, never a crash.
        private static volatile bool _initialized;
        private static volatile bool _enabled;
        private static volatile bool _sdkStarted;
        private static volatile bool _pcFacts;
        private static volatile string _userId;
        private static readonly object _initLock = new object();

        /// <summary>One budget for every error, whichever way it goes out. Tests put in one with their own clock.</summary>
        internal static ReportBudget Budget { get; set; } = new(() => DateTimeOffset.UtcNow);

        /// <summary>Default env name when Config["SentryEnvironment"] is not set.</summary>
        private const string DefaultEnvironment = "production";

        /// <summary>
        /// Baked-in Sentry DSN for the <c>kaption-desktop</c> project
        /// (EU ingest host, org <c>michal-wojciechowski-dev</c>).
        /// DSNs are write-only tokens by design — an attacker who extracts
        /// this from the binary can only SEND events to our project, never
        /// read them. Treated as public, same trust model as a public
        /// analytics write-key. Users can override by setting
        /// <c>SentryDsn</c> in <c>Config.json</c> (enterprise: point at a
        /// private Sentry or GlitchTip instance; an empty string disables sends).
        ///
        /// If this DSN ever gets abused (flood from leaked binary): create a
        /// new client key in Sentry (Project Settings → Client Keys),
        /// deactivate the old one, swap
        /// the string here, ship a patch release. Old installs stop sending
        /// crashes until they update — acceptable cost.
        /// </summary>
        private const string DefaultDsn =
            "";

        /// <summary>
        /// True after <see cref="Initialize"/> has completed at least once.
        /// </summary>
        public static bool IsInitialized => _initialized;

        /// <summary>
        /// True when the user has opted in AND the SDK is actually running.
        /// Exception-handler call sites short-circuit on this before building
        /// any large payload — an opt-in with a missing DSN still ends up false.
        /// </summary>
        public static bool IsEnabled => _initialized && _enabled && _sdkStarted;

        /// <summary>
        /// One-shot startup. Reads the user's consent + DSN from Config, starts
        /// the Sentry SDK if both are present, and logs the outcome. Safe to
        /// call multiple times — subsequent calls go through
        /// <see cref="RefreshConsent"/> semantics (start or stop the SDK).
        /// </summary>
        public static void Initialize()
        {
            lock (_initLock)
            {
                try
                {
                    _enabled = Config.Get("CrashReportingEnabled", false);
                    _pcFacts = CrashConsent.Default.Level == CrashReportLevel.WithPcFacts;
                    // Fall back to the baked default when Config doesn't carry
                    // an explicit key. This is what makes a vanilla install
                    // report to our Sentry project once the user opts in.
                    string dsn = Config.Get("SentryDsn", DefaultDsn);
                    bool hasDsn = !string.IsNullOrWhiteSpace(dsn);

                    if (_enabled && hasDsn)
                    {
                        StartSdk(dsn);
                        Logger.Log.Info(
                            "CrashReportingService initialised: consent=true, SDK started, " +
                            $"endpoint={SanitizeDsn(dsn)}");
                    }
                    else if (_enabled && !hasDsn)
                    {
                        // User opted in, but we don't have a DSN configured yet.
                        // This is the "DSN cleared in Config.json" state —
                        // log explicitly so the mismatch isn't silent.
                        Logger.Log.Warn(
                            "CrashReportingService: user opted in, but SentryDsn is empty. " +
                            "No crashes will be reported until a DSN is configured.");
                    }
                    else
                    {
                        Logger.Log.Info(
                            $"CrashReportingService initialised: consent={_enabled}. SDK not started.");
                    }

                    _initialized = true;
                }
                catch (Exception ex)
                {
                    // Initialisation should NEVER crash the app. Log and carry on
                    // in a disabled state — users shouldn't lose their sessions
                    // because of an observability issue.
                    _enabled = false;
                    _sdkStarted = false;
                    _initialized = true;
                    Logger.Log.Warn($"CrashReportingService init failed: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Re-read the consent flag from Config. Call this whenever the user
        /// flips the Settings → General toggle so the change takes effect
        /// without a relaunch. Starts or stops the Sentry SDK on the fly.
        /// </summary>
        public static void RefreshConsent()
        {
            lock (_initLock)
            {
                try
                {
                    bool newValue = Config.Get("CrashReportingEnabled", false);
                    bool prev = _enabled;
                    _enabled = newValue;
                    _pcFacts = CrashConsent.Default.Level == CrashReportLevel.WithPcFacts;
                    if (prev != newValue)
                        Logger.Log.Info($"CrashReportingService consent changed: {prev} → {newValue}");

                    string dsn = Config.Get("SentryDsn", DefaultDsn);
                    bool hasDsn = !string.IsNullOrWhiteSpace(dsn);

                    if (_enabled && hasDsn && !_sdkStarted)
                    {
                        StartSdk(dsn);
                    }
                    else if ((!_enabled || !hasDsn) && _sdkStarted)
                    {
                        StopSdk();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"CrashReportingService.RefreshConsent failed: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Keep the activation id (random, not the email) so crashes from one
        /// install group together. Our database links it to the device, so it is
        /// not anonymous and the consent text says so. Email is accepted for API
        /// symmetry but is intentionally dropped — we never ship it. Every report
        /// reads the id as it leaves, so it does not matter whether the player
        /// signed in before or after switching reports on.
        /// </summary>
        public static void SetUserContext(string userId, string email)
        {
            _userId = userId;

            if (Logger.IsDebugEnabled)
            {
                Logger.Log.Debug($"CrashReportingService user context set: id={userId ?? "(null)"}");
            }
        }

        /// <summary>
        /// Report an exception. Runs on the caller's thread — intended for use
        /// from the three global exception handlers in <c>App.xaml.cs</c>. Safe
        /// to call before <see cref="Initialize"/>: early crashes are dropped
        /// silently rather than blocking termination.
        ///
        /// The local log-line with a [CRASH-REPORT:*] prefix is kept even when
        /// the SDK is running — that way bug reports that arrive via email
        /// (user sends us app.log) still contain the trace we need, and we can
        /// grep server-side post-mortem logs for the same tag.
        ///
        /// Counts against the day's budget; <paramref name="endsApp"/> says the
        /// app closes over this one, so it goes out even when the day is used up.
        /// </summary>
        public static void ReportException(Exception ex, string contextTag = null, bool endsApp = false)
        {
            if (ex == null) return;

            string tag = string.IsNullOrEmpty(contextTag) ? "unknown" : contextTag;

            try
            {
                // Always write the local forensic record — even when opted out,
                // the in-process log4net appender captures this for the user's
                // own app.log. That's what the Logs tab surfaces.
                Logger.Log.Error($"[CRASH-REPORT:{tag}] {ex.GetType().Name}: {ex.Message}\n{ex}");

                if (!IsEnabled || !MaySend(ex, ex.Message, endsApp)) return;

                SentrySdk.CaptureException(ex, scope =>
                {
                    scope.SetTag("context", tag);
                    if (!string.IsNullOrEmpty(_userId))
                        scope.SetTag("activation_id", _userId);
                });
            }
            catch (Exception inner)
            {
                // Crash reporting itself MUST NOT crash. Swallow anything
                // that leaks out of the SDK/logger.
                try { Logger.Log.Warn($"CrashReportingService.ReportException failed: {inner.Message}"); }
                catch { /* truly last resort — give up */ }
            }
        }

        /// <summary>Whether the budget has room for this error; says once in the local log when it has not.</summary>
        internal static bool MaySend(Exception ex, string line, bool endsApp = false)
        {
            if (Budget.TryTake(ReportBudget.KeyFor(ex, line), endsApp, out string note)) return true;
            if (note != null) Logger.Log.Warn(note);
            return false;
        }

        /// <summary>
        /// Flush any queued events and release SDK resources. Called from the
        /// process-exit handler in App.xaml.cs so we don't lose the last crash
        /// on the way out. The 2 s timeout matches Sentry's own recommendation
        /// for desktop apps — longer delays risk annoying users on clean shutdown.
        /// </summary>
        public static void Shutdown()
        {
            // Take the lock so a racing RefreshConsent can't call Close in
            // parallel (Sentry's SDK tolerates it but our _sdkStarted flag
            // should only flip under one owner).
            lock (_initLock)
            {
                try
                {
                    if (_sdkStarted)
                    {
                        // Synchronous Close blocks up to the SDK's configured
                        // ShutdownTimeout (default 2 s) while it drains the
                        // queue — that's the behavior we want on exit. We
                        // can't `await` in a ProcessExit handler anyway.
                        SentrySdk.Close();
                        _sdkStarted = false;
                        Logger.Log.Debug("CrashReportingService.Shutdown: SDK closed.");
                    }
                    else
                    {
                        Logger.Log.Debug("CrashReportingService.Shutdown: SDK was not running.");
                    }
                }
                catch (Exception ex)
                {
                    // Best-effort — we're already tearing down the process.
                    try { Logger.Log.Warn($"CrashReportingService.Shutdown failed: {ex.Message}"); }
                    catch { /* give up */ }
                }
            }
        }

        // ────────────────────────────────────────────────────────────────────
        //  Internals
        // ────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Kick off the Sentry SDK. Caller must hold <see cref="_initLock"/>.
        /// No-op if the SDK is already running (protects against a double
        /// <see cref="Initialize"/> re-initialising the transport and losing
        /// any in-flight events). Options chosen for a WPF desktop app with
        /// the privacy invariants documented in the file header.
        /// </summary>
        private static void StartSdk(string dsn)
        {
            if (_sdkStarted)
            {
                // Defensive: callers holding the lock shouldn't re-enter with
                // the SDK already on, but double-Initialize is a realistic
                // scenario if a caller bypasses RefreshConsent.
                return;
            }

            try
            {
                string release = GetReleaseString();
                string environment = Config.Get("SentryEnvironment", DefaultEnvironment);

                SentrySdk.Init(o =>
                {
                    Configure(o, dsn, release, environment);
                    TestOptions?.Invoke(o);
                });

                _sdkStarted = true;
            }
            catch (Exception ex)
            {
                _sdkStarted = false;
                Logger.Log.Warn($"CrashReportingService.StartSdk failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Tests only, applied after <see cref="Configure"/>: GI-Test turns the SDK's own file writes off
        /// (its install id under %LOCALAPPDATA%\Sentry) so a test run never writes under the real profile.
        /// </summary>
        internal static Action<SentryOptions> TestOptions;

        /// <summary>
        /// The options the SDK runs with. Separate from <see cref="StartSdk"/> so a test can read the
        /// effective settings without starting the SDK (a major SDK release can flip a default).
        /// </summary>
        internal static void Configure(SentryOptions o, string dsn, string release, string environment)
        {
            o.Dsn = dsn;
            o.Release = release;                  // e.g. "Kaption@2.0.0.0"
            o.Environment = environment;          // "production" / "beta" / "dev"

            // Privacy: never enrich with OS username, local IP, or
            // request bodies. We opt-in only to what's already in
            // the caught Exception.
            o.SendDefaultPii = false;

            // Stack traces: always include, even for non-throw paths
            // (breadcrumbs/messages) — costs nothing at crash-report
            // volumes and makes grouping heuristics much sharper.
            o.AttachStacktrace = true;

            // Session tracking reports every app start and how it
            // ended: usage analytics, which has its own switch (Services/Usage). This one sends only
            // the crash reports the user opted in to. Off for good.
            o.AutoSessionTracking = false;

            // No performance tracing: transactions would be usage
            // data too (same owner rule), and the app instruments
            // none. 0 keeps the SDK from sending any transaction.
            o.TracesSampleRate = 0;

            // Structured logs and metrics are usage data as well. The app emits
            // neither, but SDK 6.13 sent both once called (EnableLogs=false did
            // not stop SentrySdk.Logger) and 7.0 removed both switches; dropping
            // them here keeps every send an error event whatever the SDK does.
            o.SetBeforeSendLog(_ => null);
            o.SetBeforeSendMetric(_ => null);

            // The SDK would send every unobserved task exception by itself, past the
            // budget. App's own handler reports them.
            o.DisableUnobservedTaskExceptionCapture();

            // Disable Sentry's own diagnostic logger — it pipes into
            // System.Diagnostics.Trace by default, which we don't use,
            // and it would double-log transport errors that already
            // land via the SDK's regular `OnError` path.
            o.Debug = false;

            // Reasonable upper bounds — desktop apps rarely generate
            // more than a handful of events per session.
            o.MaxBreadcrumbs = 50;

            // Every text of a report is cleaned as it leaves: .NET messages and
            // the SDK's own list of loaded files hold paths, and a path holds
            // the Windows username. One that cannot be cleaned stays here.
            o.SetBeforeBreadcrumb(b =>
            {
                try { return ReportScrubber.Clean(b); }
                catch { return null; }
            });
            o.SetBeforeSend((SentryEvent e, SentryHint _) =>
            {
                try { ReportScrubber.Clean(e); }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"A crash report could not be cleaned and was not sent: {ex.GetType().Name}");
                    return null;
                }
                // The SDK may capture a fatal exception before App's handler and discard the duplicate.
                // Classify that first event too, without relying on handler registration order.
                if (Services.Startup.AppControlBlock.Find(e.Exception, requireLibraryLoad: true) is { } block)
                    e.SetTag("context", block.Context);
                // The activation id or nothing: without one the SDK puts in an id of its own, which can be the network card's address.
                e.User = new SentryUser { Id = _userId };
                // The one place every event passes (appender, ReportException, the PC check): facts only on the new consent.
                // The SDK adds the machine's memory ("Memory Info") and the thread pool's minimum, which is the core
                // count ("ThreadPool Info"), by itself: only the new text names them.
                try
                {
                    if (_pcFacts) AddPcFacts(e);
                    else { e.Contexts.Remove("Memory Info"); e.Contexts.Remove("ThreadPool Info"); }
                }
                catch { /* a report without facts still goes */ }
                return e;
            });
        }

        /// <summary>The PC check's reports, through the player's consent.</summary>
        public static Services.Diagnostics.IPcReports PcReports { get; } = new SentryPcReports();

        private sealed class SentryPcReports : Services.Diagnostics.IPcReports
        {
            public bool CannotKeepUp(Services.Diagnostics.PcReason reason)
            {
                // It is about the PC, so it needs the consent that names PC facts.
                if (!IsEnabled || !_pcFacts) return false;
                try
                {
                    SentrySdk.CaptureMessage("Reading cannot keep up on this PC", scope =>
                    {
                        scope.SetFingerprint(new[] { "pc-cannot-keep-up" });
                        scope.SetTag("context", "pc-check");
                        scope.SetTag("pc_check.reason", reason.ToString());
                    }, SentryLevel.Warning);
                    return true;
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"PC check report failed: {ex.Message}");
                    return false;
                }
            }

            public void RecoveryExhausted()
            {
                // The Error line this replaces went out on any consent; so does this event, with facts only on the new one.
                if (!IsEnabled) return;
                try
                {
                    SentrySdk.CaptureMessage("Reading timed out even on the processor with the compatibility model", scope =>
                    {
                        scope.SetFingerprint(new[] { "ocr-recovery-exhausted" });
                        scope.SetTag("context", "ocr-recovery");
                    }, SentryLevel.Error);
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"Recovery-exhausted report failed: {ex.Message}");
                }
            }
        }

        /// <summary>Memory, cores, processor and graphics card, the reader and its read times: tags to filter by, a context to read.</summary>
        private static void AddPcFacts(SentryEvent e)
        {
            var pc = Services.Diagnostics.PcSnapshot.Current;
            var reader = Services.Diagnostics.PcSnapshot.Reader;
            var context = new System.Collections.Generic.Dictionary<string, object>();
            if (pc != null)
            {
                e.SetTag("pc.memory_gb", Services.Diagnostics.PcSnapshot.Gb(pc.TotalMemoryBytes));
                e.SetTag("pc.cores", pc.LogicalCores.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (!string.IsNullOrWhiteSpace(pc.CpuName)) e.SetTag("pc.cpu", pc.CpuName.Trim());
                if (pc.MainGpu is { } gpu) e.SetTag("pc.gpu", gpu.Name);
                context["memory_gb"] = Services.Diagnostics.PcSnapshot.Gb(pc.TotalMemoryBytes);
                if (Services.Diagnostics.SystemMemory.Read() is { } now)
                    context["free_memory_gb"] = Services.Diagnostics.PcSnapshot.Gb(now.AvailablePhysical);
                context["logical_cores"] = pc.LogicalCores;
                context["cpu"] = pc.CpuName;
                // Names only: the consent text and the policy name no graphics memory or processor level.
                context["gpus"] = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(pc.Gpus, g => g.Name));
                context["windows"] = pc.WindowsVersion;
            }
            if (reader != null)
            {
                e.SetTag("reader.provider", reader.Provider);
                e.SetTag("reader.model", reader.Model);
                context["reader_warm_up_ms"] = reader.WarmUpMs;
                var (initial, median) = Services.Diagnostics.PcCheck.Default.Timings.WindowMedians();
                if (initial > 0) context["initial_median_read_ms"] = Math.Round(initial);
                if (median > 0) context["median_read_ms"] = Math.Round(median);
            }
            if (context.Count > 0) e.Contexts["pc"] = context;
        }

        /// <summary>Close the SDK. Caller must hold <see cref="_initLock"/>.</summary>
        private static void StopSdk()
        {
            try
            {
                SentrySdk.Close();
                _sdkStarted = false;
                Logger.Log.Info("CrashReportingService: SDK stopped (consent withdrawn or DSN cleared).");
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"CrashReportingService.StopSdk failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Build the <c>Release</c> tag Sentry groups events by.
        /// Format follows Sentry's convention: <c>{project}@{version}</c>.
        /// </summary>
        private static string GetReleaseString()
        {
            try
            {
                var v = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0";
                return $"Kaption@{v}";
            }
            catch
            {
                return "Kaption@unknown";
            }
        }

        /// <summary>
        /// Mask the key portion of a DSN before logging it. DSNs are designed
        /// to be public (anyone knowing it can only SEND events to the project,
        /// not read them), but we still avoid writing the full string to the
        /// Logs tab where it could end up in screenshots.
        /// </summary>
        private static string SanitizeDsn(string dsn)
        {
            if (string.IsNullOrEmpty(dsn)) return "(unset)";
            try
            {
                var u = new Uri(dsn);
                return $"{u.Scheme}://***@{u.Host}{u.AbsolutePath}";
            }
            catch
            {
                return "(set)";
            }
        }
    }
}
