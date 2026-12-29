using System;

namespace GI_Subtitles.Services.Diagnostics
{
    /// <summary>Reads in a stretch of play: counts are exact, times come from the last <see cref="ReadTimings.Capacity"/> reads.</summary>
    public readonly record struct ReadSummary(int Reads, int Timeouts, int WithLine, double MedianMs, double P90Ms, double LongestMs)
    {
        public static readonly ReadSummary Empty = new(0, 0, 0, 0, 0, 0);

        /// <summary>Share of finished reads that gave a line, 0..1.</summary>
        public double LineShare => Reads - Timeouts > 0 ? (double)WithLine / (Reads - Timeouts) : 0;
    }

    /// <summary>
    /// How long each read of the game's text took. The read path only writes a number into a fixed array; medians and
    /// percentiles are worked out when a summary is asked for (session end, every 30 minutes, every few reads for the
    /// PC check). A timeout is kept as its limit, negated, so it counts in the median as the slow read it was.
    /// </summary>
    public sealed class ReadTimings
    {
        /// <summary>About an hour of play at the usual read rate; longer periods keep exact counts and the newest times.</summary>
        public const int Capacity = 4096;

        private readonly float[] _ms = new float[Capacity];
        private readonly float[] _scratch = new float[Capacity];
        private readonly object _gate = new();
        private long _written;      // entries ever written to the ring
        private long _periodStart;  // first entry of the current summary period
        private long _windowStart;  // first entry the PC check judges (moves on a reader rebuild and a new session)
        private int _reads, _timeouts, _withLine;
        private int _skip;
        private double _initialMedian;

        /// <summary>Entries ever written; the PC check measures how long slowness lasted in these.</summary>
        public long Written { get { lock (_gate) return _written; } }

        /// <summary>Subtitles started again: the PC check judges only this session's reads (warm-ups are the reader's).</summary>
        public void StartWindow()
        {
            lock (_gate)
            {
                _windowStart = _written;
                _initialMedian = 0;
            }
        }

        /// <summary>A new reader: its first <paramref name="warmUpReads"/> reads build shapes and are not judged.</summary>
        public void ReaderBuilt(int warmUpReads)
        {
            lock (_gate)
            {
                _windowStart = _written;
                _initialMedian = 0;
                _skip = Math.Max(0, warmUpReads);
            }
        }

        /// <summary>A finished read. False when it was a warm-up read and was not kept.</summary>
        public bool Record(double ms, bool gaveLine)
        {
            lock (_gate)
            {
                if (_skip > 0) { _skip--; return false; }
                AppendLocked((float)Math.Max(0, ms));
                if (gaveLine) _withLine++;
                return true;
            }
        }

        /// <summary>A read that hit the live-frame limit.</summary>
        public void RecordTimeout(double limitMs)
        {
            lock (_gate)
            {
                AppendLocked(-(float)Math.Max(1, limitMs));
                _timeouts++;
            }
        }

        private void AppendLocked(float value)
        {
            _ms[_written % Capacity] = value;
            _written++;
            _reads++;
            // Save one number before the ring wraps. A half-hour summary does not restart this comparison.
            if (_written - _windowStart == PcVerdicts.WindowReads)
                _initialMedian = SummarizeLocked(_windowStart, -1, -1).MedianMs;
        }

        /// <summary>Both medians must belong to the same reader and session, even during a rebuild.</summary>
        internal (double Initial, double Recent) WindowMedians()
        {
            lock (_gate)
            {
                long from = Math.Max(_windowStart, _written - PcVerdicts.WindowReads);
                return (_initialMedian, SummarizeLocked(from, -1, -1).MedianMs);
            }
        }

        /// <summary>The current period (since the last <see cref="StartPeriod"/>).</summary>
        public ReadSummary Period()
        {
            lock (_gate) return SummarizeLocked(_periodStart, _reads, _withLine);
        }

        /// <summary>Starts a new period: the next summary counts from here.</summary>
        public void StartPeriod()
        {
            lock (_gate)
            {
                _periodStart = _written;
                _reads = _timeouts = _withLine = 0;
            }
        }

        /// <summary>The newest <paramref name="count"/> reads of the current reader, for the PC check.</summary>
        public ReadSummary Recent(int count)
        {
            lock (_gate)
            {
                long from = Math.Max(_windowStart, _written - Math.Min(count, Capacity));
                return SummarizeLocked(from, -1, -1);
            }
        }

        private ReadSummary SummarizeLocked(long from, int reads, int withLine)
        {
            from = Math.Max(from, _written - Capacity);
            int n = (int)(_written - from);
            if (n <= 0) return reads > 0 ? new ReadSummary(reads, _timeouts, withLine, 0, 0, 0) : ReadSummary.Empty;
            int timeouts = 0;
            for (int i = 0; i < n; i++)
            {
                float v = _ms[(from + i) % Capacity];
                if (v < 0) { timeouts++; v = -v; }
                _scratch[i] = v;
            }
            Array.Sort(_scratch, 0, n);
            double median = n % 2 == 1 ? _scratch[n / 2] : (_scratch[n / 2 - 1] + _scratch[n / 2]) / 2.0;
            double p90 = _scratch[Math.Min(n - 1, (int)Math.Ceiling(0.9 * n) - 1)];
            double longest = _scratch[n - 1];
            // A period keeps exact counts; a window counts what it holds.
            return reads >= 0
                ? new ReadSummary(reads, _timeouts, withLine, median, p90, longest)
                : new ReadSummary(n, timeouts, 0, median, p90, longest);
        }
    }
}
