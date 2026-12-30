using System;
using System.Collections.Generic;

namespace GI_Subtitles.Common
{
    // Secure desktop prompts can make screen capture fail on every OCR tick and flood the log.
    internal sealed class ThrottledLogger
    {
        // Exception messages form an unbounded key set. Resetting costs at most one extra line per key.
        private const int MaxTrackedKeys = 64;

        private readonly TimeSpan _interval;
        private readonly object _gate = new object();
        private readonly Dictionary<string, Entry> _entries =
            new Dictionary<string, Entry>(StringComparer.Ordinal);

        public ThrottledLogger(TimeSpan interval)
        {
            if (interval <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(interval));
            _interval = interval;
        }

        public bool ShouldLog(string key, out int suppressedSinceLastLog)
            => ShouldLog(key, DateTime.UtcNow, out suppressedSinceLastLog);

        public bool ShouldLog(string key, DateTime utcNow, out int suppressedSinceLastLog)
        {
            key = key ?? string.Empty;
            lock (_gate)
            {
                if (_entries.Count >= MaxTrackedKeys && !_entries.ContainsKey(key))
                    _entries.Clear();

                if (!_entries.TryGetValue(key, out Entry entry))
                {
                    _entries[key] = new Entry { LastLoggedUtc = utcNow, Suppressed = 0 };
                    suppressedSinceLastLog = 0;
                    return true;
                }

                if (utcNow - entry.LastLoggedUtc < _interval && utcNow >= entry.LastLoggedUtc)
                {
                    entry.Suppressed++;
                    _entries[key] = entry;
                    suppressedSinceLastLog = 0;
                    return false;
                }

                suppressedSinceLastLog = entry.Suppressed;
                _entries[key] = new Entry { LastLoggedUtc = utcNow, Suppressed = 0 };
                return true;
            }
        }

        // Reset after recovery so the next failure is logged immediately.
        public void Reset(string key)
        {
            lock (_gate)
            {
                _entries.Remove(key ?? string.Empty);
            }
        }

        public void ResetAll()
        {
            lock (_gate)
            {
                _entries.Clear();
            }
        }

        public string SuppressionSuffix(int suppressedSinceLastLog)
        {
            return suppressedSinceLastLog <= 0
                ? string.Empty
                : $" ({suppressedSinceLastLog} identical occurrences suppressed in the last " +
                  $"{_interval.TotalSeconds:F0}s)";
        }

        private struct Entry
        {
            public DateTime LastLoggedUtc;
            public int Suppressed;
        }
    }
}
