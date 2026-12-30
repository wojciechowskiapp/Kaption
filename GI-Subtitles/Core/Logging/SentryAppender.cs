using System;
using GI_Subtitles.Services.Observability;
using log4net.Appender;
using log4net.Core;
using Sentry;

namespace GI_Subtitles.Core.Logging
{
    // Forward Error and Fatal only with current consent. Expected warnings stay local.
    // Reports share the exception budget and still pass through the SDK's privacy filter.
    public class SentryAppender : AppenderSkeleton
    {
        // Ignore the service's own error lines to prevent recursive reporting.
        private const string CrashReportMarker = "[CRASH-REPORT:";

        // log4net appends on the calling thread. Suppress forwarding while
        // that thread reports the exception separately.
        [ThreadStatic] private static bool _notForwarded;

        public static void LogWithoutForwarding(Action log)
        {
            bool outer = _notForwarded;
            _notForwarded = true;
            try { log(); }
            finally { _notForwarded = outer; }
        }

        protected override void Append(LoggingEvent loggingEvent)
        {
            if (loggingEvent == null) return;
            if (loggingEvent.Level == null) return;
            if (loggingEvent.Level < Level.Error) return;
            if (_notForwarded) return;
            if (!CrashReportingService.IsEnabled) return;

            try
            {
                string message = loggingEvent.RenderedMessage ?? string.Empty;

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
                    // Some callers embed the exception in the message,
                    // so Sentry groups these events by message.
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
                // Throwing here could make log4net report its own failure recursively.
            }
        }
    }
}
