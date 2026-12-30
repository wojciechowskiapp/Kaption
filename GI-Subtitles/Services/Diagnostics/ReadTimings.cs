using System;

namespace GI_Subtitles.Services.Diagnostics
{
    public readonly record struct ReadSummary(int Reads, int Timeouts, int WithLine, double MedianMs, double P90Ms, double LongestMs)
    {
        public static readonly ReadSummary Empty = new(0, 0, 0, 0, 0, 0);

        /// <summary>Share of finished reads that gave a line, 0..1.</summary>
        public double LineShare => Reads - Timeouts > 0 ? (double)WithLine / (Reads - Timeouts) : 0;
    }

    // Calculate percentiles only on demand. A negative duration marks a timeout
    // and its magnitude counts toward the median.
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

        public long Written { get { lock (_gate) return _written; } }

        // Judge only this session. Warm-up belongs to the reader and can span session starts.
        public void StartWindow()
        {
            lock (_gate)
            {
                _windowStart = _written;
                _initialMedian = 0;
            }
        }

        // Exclude initial reads that build the new reader's shapes.
        public void ReaderBuilt(int warmUpReads)
        {
            lock (_gate)
            {
                _windowStart = _written;
                _initialMedian = 0;
                _skip = Math.Max(0, warmUpReads);
            }
        }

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

        public ReadSummary Period()
        {
            lock (_gate) return SummarizeLocked(_periodStart, _reads, _withLine);
        }

        public void StartPeriod()
        {
            lock (_gate)
            {
                _periodStart = _written;
                _reads = _timeouts = _withLine = 0;
            }
        }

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
