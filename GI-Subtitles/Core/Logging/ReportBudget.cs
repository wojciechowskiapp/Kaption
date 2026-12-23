using System;
using System.Collections.Generic;
using System.Linq;

namespace GI_Subtitles.Core.Logging
{
    /// <summary>
    /// How many errors one PC may send, whichever way they go out (an Error line or ReportException). Sentry's free plan takes
    /// 5,000 events a month for everyone together, so an error in a loop gets a few reports and the rest of the day's total
    /// stays for other errors. Refilled daily: Kaption can run in the tray for weeks. Kept in memory, so a restart refills it.
    /// </summary>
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

        /// <summary>
        /// What makes two errors the same one: the type and the first frame of ours, looked for in the inner exceptions too (an
        /// unobserved task's own exception has no frames). The deepest frame is mostly .NET's, shared by every failed file or
        /// request, so without a frame of ours the start of the line tells them apart.
        /// </summary>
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

        /// <summary>
        /// True when this error may be sent now. An error that ends the app needs room for itself only: it goes out even when
        /// others have used up the day. <paramref name="note"/> is a line for the local log, given once a day for each error
        /// that is held back and once for the total.
        /// </summary>
        public bool TryTake(string error, bool endsApp, out string note)
        {
            note = null;
            DateTimeOffset now = _now();
            lock (_lock)
            {
                // Before the start: the PC's clock was set back.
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
