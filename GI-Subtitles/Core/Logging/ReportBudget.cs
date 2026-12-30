using System;
using System.Collections.Generic;
using System.Linq;

namespace GI_Subtitles.Core.Logging
{
    // Both reporting paths share Sentry's 5,000 monthly events. Limit repeated errors to leave room for others.
    // Reset daily for long tray sessions. Restarting also clears the in-memory counts.
    internal sealed class ReportBudget
    {
        internal const int PerDay = 20;
        internal const int PerError = 3;
        private static readonly TimeSpan Day = TimeSpan.FromDays(1);
        /// <summary>The same error again this soon is the same occurrence.</summary>
        private static readonly TimeSpan Repeat = TimeSpan.FromSeconds(60);
        private static readonly string[] OwnNamespaces = [" GI_Subtitles.", " PaddleOCRSharp.", " Screenshot."];

        private readonly Func<DateTimeOffset> _now;
        private readonly object _lock = new();
        private readonly Dictionary<string, (int Sent, DateTimeOffset Last, bool Told)> _errors = [];
        private DateTimeOffset _dayStart;
        private int _sent;
        private bool _spentTold;

        public ReportBudget(Func<DateTimeOffset> now) => _now = now;

        // Search inner exceptions for an app frame because unobserved tasks can lack a stack.
        // Use the message prefix if only shared framework frames are available.
        public static string KeyFor(Exception ex, string line)
        {
            string start = line is { Length: > 200 } ? line[..200] : line;
            if (ex == null) return "line|" + start;
            for (var e = ex; e != null; e = e.InnerException)
                if (Frames(e).FirstOrDefault(f => OwnNamespaces.Any(f.Contains)) is { } own) return e.GetType().FullName + "|" + own;
            var root = ex.GetBaseException();
            return root.GetType().FullName + "|" + Frames(root).FirstOrDefault() + "|" + start;
        }

        private static IEnumerable<string> Frames(Exception e) =>
            (e.StackTrace ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(f => f.TrimEnd());

        // Errors that end the app bypass the daily total but still count toward the per-error limit.
        // Log each limit locally at most once per day.
        public bool TryTake(string error, bool endsApp, out string note)
        {
            note = null;
            DateTimeOffset now = _now();
            lock (_lock)
            {
                // Reset the window if the PC clock moves behind its start.
                if (now - _dayStart >= Day || now < _dayStart)
                {
                    _dayStart = now;
                    _errors.Clear();
                    _sent = 0;
                    _spentTold = false;
                }

                _errors.TryGetValue(error, out var seen);
                if (seen.Sent >= PerError)
                {
                    if (!seen.Told) note = $"Crash reports: this error went out {PerError} times today, so until tomorrow it stays in this log only: {error}";
                    _errors[error] = seen with { Told = true };
                    return false;
                }
                if (!endsApp && seen.Sent > 0 && now - seen.Last < Repeat) return false;
                if (!endsApp && _sent >= PerDay)
                {
                    if (!_spentTold) note = $"Crash reports: today's {PerDay} are used up, so until tomorrow further errors stay in this log only.";
                    _spentTold = true;
                    return false;
                }

                _sent++;
                _errors[error] = (seen.Sent + 1, now, false);
                return true;
            }
        }
    }
}
