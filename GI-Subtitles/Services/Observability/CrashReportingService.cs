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
    /// Never send email, usernames, machine names, tokens, full paths, request bodies, settings or screenshots.
    /// Drop reports that cannot be scrubbed.
    /// </summary>
    public static class CrashReportingService
    {
        // Exception handlers read these flags without locking.
        // A race can at most duplicate a log line.
        private static volatile bool _initialized;
        private static volatile bool _enabled;
        private static volatile bool _sdkStarted;
        private static volatile bool _pcFacts;
        private static volatile string _userId;
        private static readonly object _initLock = new object();

        // Sentry retains EU events for 30 days. Allow 20 errors daily per install within 5,000 events a month.
        // Limit PC warnings to one a day and exhausted recovery reports to one per run.
        internal static ReportBudget Budget { get; set; } = new(() => DateTimeOffset.UtcNow);

        private const string DefaultEnvironment = "production";

        // The public DSN can only submit events. An empty override disables sending.
        private const string DefaultDsn =
            "";

        public static bool IsInitialized => _initialized;

        /// <summary>
        /// Check SDK readiness before building a payload.
        /// Consent alone does not guarantee a configured destination.
        /// </summary>
        public static bool IsEnabled => _initialized && _enabled && _sdkStarted;

        public static void Initialize()
        {
            lock (_initLock)
            {
                try
                {
                    _enabled = Config.Get("CrashReportingEnabled", false);
                    _pcFacts = CrashConsent.Default.Level >= CrashReportLevel.WithPcFacts;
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
                    // A reporting failure must never interrupt the player's session.
                    _enabled = false;
                    _sdkStarted = false;
                    _initialized = true;
                    Logger.Log.Warn($"CrashReportingService init failed: {ex.Message}");
                }
            }
        }

        /// <summary>Apply consent changes immediately without waiting for a restart.</summary>
        public static void RefreshConsent()
        {
            lock (_initLock)
            {
                try
                {
                    bool newValue = Config.Get("CrashReportingEnabled", false);
                    bool prev = _enabled;
                    _enabled = newValue;
                    _pcFacts = CrashConsent.Default.Level >= CrashReportLevel.WithPcFacts;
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
        /// Read the activation ID at send time to group reports by install. It links to a device and is identifiable.
        /// Never send the email address.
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
        /// Global handlers run on the caller's thread and must not wait for initialization.
        /// Fatal errors bypass the daily limit.
        /// </summary>
        public static void ReportException(Exception ex, string contextTag = null, bool endsApp = false)
        {
            if (ex == null) return;

            string tag = string.IsNullOrEmpty(contextTag) ? "unknown" : contextTag;

            try
            {
                // Keep a local trace for the player's Logs tab even when reporting is disabled.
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
                // Do not let reporting throw from an exception handler.
                try { Logger.Log.Warn($"CrashReportingService.ReportException failed: {inner.Message}"); }
                catch { }
            }
        }

        internal static bool MaySend(Exception ex, string line, bool endsApp = false)
        {
            if (Budget.TryTake(ReportBudget.KeyFor(ex, line), endsApp, out string note)) return true;
            if (note != null) Logger.Log.Warn(note);
            return false;
        }

        public static void Shutdown()
        {
            // Serialize shutdown with consent changes so only one caller closes the SDK.
            lock (_initLock)
            {
                try
                {
                    if (_sdkStarted)
                    {
                        // ProcessExit cannot await a flush.
                        // Allow up to two seconds to send the last crash.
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
                    try { Logger.Log.Warn($"CrashReportingService.Shutdown failed: {ex.Message}"); }
                    catch { }
                }
            }
        }

        // Hold _initLock. Reinitializing the transport can lose in-flight events.
        private static void StartSdk(string dsn)
        {
            if (_sdkStarted)
            {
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

        // Tests disable Sentry's install ID writes to keep the real Windows profile untouched.
        internal static Action<SentryOptions> TestOptions;

        // Check effective privacy settings independently of SDK
        // startup because defaults can change.
        internal static void Configure(SentryOptions o, string dsn, string release, string environment)
        {
            o.Dsn = dsn;
            o.Release = release;
            o.Environment = environment;

            // Do not add the OS username, local IP or request bodies.
            o.SendDefaultPii = false;

            // Stack traces improve grouping even for messages without an exception.
            o.AttachStacktrace = true;

            // Session tracking records launches and exits.
            // Usage data requires separate consent.
            o.AutoSessionTracking = false;

            // Tracing also sends usage data.
            o.TracesSampleRate = 0;

            // Drop logs and metrics at send time.
            // SDK logging switches alone may still allow those usage events.
            o.SetBeforeSendLog(_ => null);
            o.SetBeforeSendMetric(_ => null);

            // The app handler applies the daily budget. Automatic task reports would bypass it.
            o.DisableUnobservedTaskExceptionCapture();

            // SDK diagnostics duplicate transport errors already reported through OnError.
            o.Debug = false;

            o.MaxBreadcrumbs = 50;

            // Paths in exceptions and module lists can expose the Windows username.
            // Drop events if cleaning fails.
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
                // Sentry may capture a fatal error first and discard our duplicate.
                // Classify it regardless of handler order.
                if (Services.Startup.AppControlBlock.Find(e.Exception, requireLibraryLoad: true) is { } block)
                    e.SetTag("context", block.Context);
                // Remove fallback IDs because the SDK may use a network adapter address.
                e.User = new SentryUser { Id = _userId };
                // Consent text 2 or later must cover PC facts. Sentry includes memory and exposes core count
                // through thread pool minimums even without explicit tags.
                try
                {
                    if (_pcFacts) AddPcFacts(e);
                    else { e.Contexts.Remove("Memory Info"); e.Contexts.Remove("ThreadPool Info"); }
                }
                catch { /* a report without facts still goes */ }
                return e;
            });
        }

        public static Services.Diagnostics.IPcReports PcReports { get; } = new SentryPcReports();

        private sealed class SentryPcReports : Services.Diagnostics.IPcReports
        {
            public bool CannotKeepUp(Services.Diagnostics.PcReason reason)
            {
                // This report requires consent to PC details.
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
                // All consent versions cover this error. Add PC facts only when authorized.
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

        // Sentry groups releases by project@version.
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

        // Mask the DSN key so it stays out of screenshots of the Logs tab.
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
