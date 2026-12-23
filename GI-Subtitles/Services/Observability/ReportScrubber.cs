using System.Linq;
using GI_Subtitles.Services.Diagnostics;
using Sentry;

namespace GI_Subtitles.Services.Observability
{
    /// <summary>
    /// Takes the player's Windows name, their folders and any secret out of a crash report, in every field the SDK fills
    /// with text of ours or of Windows. The rules are <see cref="LogRedactor"/>'s; this class knows where the text is.
    /// A new SDK field shows up in CrashReportingSdkTests, which reads every string of a sent event.
    /// </summary>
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
                // Exception.Data, copied by the SDK.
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

        /// <summary>The SDK leaves one with an exception's message on every report after it; BeforeSend cannot change them.</summary>
        public static Breadcrumb Clean(Breadcrumb b) => new(
            LogRedactor.ScrubForReport(b.Message), b.Type,
            b.Data?.ToDictionary(p => p.Key, p => LogRedactor.ScrubForReport(p.Value)), b.Category, b.Level);

        /// <summary>The folders a build was made in: a player who builds Kaption has them under their own name.</summary>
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

        /// <summary>Numbers stay; anything else goes as its cleaned text, never as an object nobody looked into.</summary>
        private static object Value(object value) =>
            value is null || value.GetType().IsPrimitive ? value : LogRedactor.ScrubForReport(value.ToString());
    }
}
