// ─────────────────────────────────────────────────────────────────────────────
//  SentryAppender.cs
//  ---------------------------------------------------------------------------
//  log4net → Sentry bridge. Every Error/Fatal LoggingEvent the app
//  emits is automatically forwarded to Sentry without touching the 140+
//  existing Logger.Log.Error(...) call sites. Drop-in: register once at
//  startup (see Logger.RegisterSentryAppender) and every swallowed-catch
//  that logs at Error level surfaces in the dashboard from then on.
//
//  Why a log4net appender instead of editing every catch:
//    * Most catches do `Logger.Log.Error($"X failed: {ex}")` and never
//      bubble the exception. App.xaml.cs only forwards UNHANDLED exceptions
//      to Sentry, so swallowed catches would be invisible there — that's
//      why the ChooseRegion OverflowException never reached the dashboard.
//    * Adding one CrashReportingService.ReportException call per catch is
//      140+ touch-points that future code will inevitably forget. An
//      appender hooks the existing convention exactly once.
//
//  What this appender does NOT do:
//    * Forward Warn/Info/Debug. log4net Error+ is the right gate — Warn in
//      this codebase is reserved for expected non-fatal conditions
//      (unauthenticated session, cleanup failures, missing config keys).
//      Forwarding Warn would drown the dashboard in noise.
//    * Send when the user has opted out. Checks CrashReportingService.IsEnabled
//      on every call and no-ops when consent is false (or the SDK never
//      started). Same privacy contract as the rest of the crash pipeline.
//    * Bypass the BeforeSend hook in CrashReportingService.StartSdk — events
//      flow through SentrySdk.CaptureException/CaptureMessage which still
//      run the BeforeSend scrubber on every payload.
//
//  Quota / abuse protection. Sentry's free Developer plan allows 5,000
//  errors a month for the whole org, and per-key rate limits are a
//  Business-plan feature, so ReportBudget is the only guard, shared with
//  CrashReportingService.ReportException: at most 3 events a day of one error,
//  20 a day in all, and none within 60 s of the same one. Sentry groups
//  duplicates anyway, but each still counts against the quota.
//
//  Recursion guard:
//    * CrashReportingService.ReportException emits a `[CRASH-REPORT:*]` log
//      line so user.app.log retains forensic detail even when the SDK is
//      offline. If this appender forwarded those lines we'd recurse into
//      the SDK indefinitely. Filter messages whose rendered text starts
//      with `[CRASH-REPORT:` and they bypass the appender entirely.
//
//  Failure isolation: every operation is wrapped in try/catch. An appender
//  that throws during Append is catastrophic — log4net would loop trying
//  to log the failure of the log call. Anything we can't handle gets
//  swallowed and forgotten.
// ─────────────────────────────────────────────────────────────────────────────

using System;
using GI_Subtitles.Services.Observability;
using log4net.Appender;
using log4net.Core;
using Sentry;

namespace GI_Subtitles.Core.Logging
{
    /// <summary>
    /// log4net appender that forwards Error+ events to the Sentry SDK
    /// (which CrashReportingService points at Sentry). Attaches to the
    /// log4net root in <see cref="GI_Subtitles.Common.Logger.RegisterSentryAppender"/>.
    /// </summary>
    public class SentryAppender : AppenderSkeleton
    {
        /// <summary>
        /// Marker on log lines we emit ourselves — filtered out to break the
        /// CrashReportingService.ReportException → Logger.Log.Error → appender
        /// → CaptureException recursion.
        /// </summary>
        private const string CrashReportMarker = "[CRASH-REPORT:";

        /// <summary>
        /// True on this thread while a caller logs a line whose exception it reports to Sentry itself (App's
        /// unhandled-exception handlers): one crash, one event. KAPTION-DESKTOP-4 and -5 were one crash, once each way.
        /// </summary>
        [ThreadStatic] private static bool _notForwarded;

        /// <summary>Runs <paramref name="log"/> with this appender skipping its lines (log4net appends on the caller's thread).</summary>
        public static void LogWithoutForwarding(Action log)
        {
            bool outer = _notForwarded;
            _notForwarded = true;
            try { log(); }
            finally { _notForwarded = outer; }
        }

        protected override void Append(LoggingEvent loggingEvent)
        {
            // Bail as cheaply as possible when we won't forward anyway.
            if (loggingEvent == null) return;
            if (loggingEvent.Level == null) return;
            if (loggingEvent.Level < Level.Error) return;
            if (_notForwarded) return;
            if (!CrashReportingService.IsEnabled) return;

            try
            {
                string message = loggingEvent.RenderedMessage ?? string.Empty;

                // Skip lines we wrote ourselves to avoid an infinite recursion
                // (CrashReportingService.ReportException logs at Error level).
                if (message.StartsWith(CrashReportMarker, StringComparison.Ordinal))
                    return;

                Exception ex = loggingEvent.ExceptionObject;

                if (!CrashReportingService.MaySend(ex, message)) return;

                string loggerName = loggingEvent.LoggerName ?? "log4net";
                string contextTag = "log4net:" + loggerName;

                if (ex != null)
                {
                    SentrySdk.CaptureException(ex, scope =>
                    {
                        scope.SetTag("context", contextTag);
                        scope.SetTag("log_level", loggingEvent.Level.Name);
                        if (!string.IsNullOrEmpty(message))
                            scope.SetExtra("log_message", message); // cleaned, then cut, in ReportScrubber
                    });
                }
                else
                {
                    // No structured exception attached — most call sites format
                    // the exception into the message string instead of using
                    // the 2-arg Error(message, exception) overload. We still
                    // get an event, just with looser grouping (by message hash).
                    SentrySdk.CaptureMessage(
                        message,
                        scope =>
                        {
                            scope.SetTag("context", contextTag);
                            scope.SetTag("log_level", loggingEvent.Level.Name);
                        },
                        SentryLevel.Error);
                }
            }
            catch
            {
                // Never let an appender throw — log4net would loop trying to
                // log the failure. Silent drop is the right answer here.
            }
        }
    }
}
