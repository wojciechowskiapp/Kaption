using System.Linq;
using GI_Subtitles.Services.Diagnostics;
using Sentry;

namespace GI_Subtitles.Services.Observability
{
    // Scrub every SDK text field for Windows names, paths and secrets.
    // New fields need the same coverage.
    internal static class ReportScrubber
    {
        /// <summary>Longest log line in a report, as the privacy policy says. Cut after cleaning, so half a token never stays.</summary>
        private const int MaxLogLine = 2000;

        public static void Clean(SentryEvent e)
        {
            if (e.Message is { } message)
                e.Message = new SentryMessage { Message = LogLine(message.Message), Formatted = LogLine(message.Formatted) };

            foreach (var ex in e.SentryExceptions ?? [])
            {
                ex.Value = LogRedactor.ScrubForReport(ex.Value);
                // The SDK copies Exception.Data.
                if (ex.Mechanism?.Data is { Count: > 0 } data)
                    foreach (string key in data.Keys.ToList()) data[key] = Value(data[key]);
                Clean(ex.Stacktrace);
            }
            foreach (var thread in e.SentryThreads ?? []) Clean(thread.Stacktrace);

            // Kaption is installed under the player's profile, so the path of each of its files names them.
            foreach (var image in e.DebugImages ?? [])
            {
                image.CodeFile = LogRedactor.ScrubForReport(image.CodeFile);
                image.DebugFile = LogRedactor.ScrubForReport(image.DebugFile);
            }

            foreach (var (key, value) in e.Extra.ToList())
                e.SetExtra(key, value is string line ? LogLine(line) : Value(value));
        }

        /// <summary>
        /// Exception messages persist in later breadcrumbs and cannot be changed in BeforeSend.
        /// </summary>
        public static Breadcrumb Clean(Breadcrumb b) => new(
            LogRedactor.ScrubForReport(b.Message), b.Type,
            b.Data?.ToDictionary(p => p.Key, p => LogRedactor.ScrubForReport(p.Value)), b.Category, b.Level);

        // Local build paths can expose the player's username.
        private static void Clean(SentryStackTrace trace)
        {
            foreach (var frame in trace?.Frames ?? [])
            {
                frame.AbsolutePath = LogRedactor.ScrubForReport(frame.AbsolutePath);
                frame.FileName = LogRedactor.ScrubForReport(frame.FileName);
            }
        }

        private static string LogLine(string text)
        {
            text = LogRedactor.ScrubForReport(text);
            return text?.Length > MaxLogLine ? text[..MaxLogLine] : text;
        }

        // Only numbers are safe as-is. Convert other objects to scrubbed text.
        private static object Value(object value) =>
            value is null || value.GetType().IsPrimitive ? value : LogRedactor.ScrubForReport(value.ToString());
    }
}
