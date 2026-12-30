using System;
using System.Collections.Generic;

namespace GI_Subtitles.Services.OCR
{
    // Capture counters under the policy lock so the log
    // describes the decision made at that instant.
    internal readonly struct OcrRecoveryDecision
    {
        public OcrRecoveryDecision(bool shouldRecover, int consecutiveTimeouts, int timeoutsInWindow)
        {
            ShouldRecover = shouldRecover;
            ConsecutiveTimeouts = consecutiveTimeouts;
            TimeoutsInWindow = timeoutsInWindow;
        }

        public bool ShouldRecover { get; }

        public int ConsecutiveTimeouts { get; }

        public int TimeoutsInWindow { get; }
    }

    // PP-OCRv6 on DirectML can alternate successes with 15 s stalls. A consecutive count alone misses this.
    // Lock state because timeouts can arrive on the UI thread or an async continuation.
    internal sealed class OcrRecoveryPolicy
    {
        public const int ConsecutiveTimeoutsBeforeRecovery = 2;

        public const int WindowedTimeoutsBeforeRecovery = 3;

        public static readonly TimeSpan RecoveryWindow = TimeSpan.FromSeconds(120);

        // Bound history even if the system clock jumps.
        private const int MaxTrackedTimeouts = 32;

        /// <summary>Reads in a row that threw. A single one can be a driver hiccup.</summary>
        public const int ErrorsBeforeRecovery = 3;

        // The pause before the same picture is read again; the last step repeats.
        private static readonly double[] ErrorPauseSeconds = { 0.5, 2, 5 };
        private static readonly double[] TimeoutPauseSeconds = { 3, 10, 30 };

        private readonly object _gate = new object();
        private readonly List<DateTime> _timeouts = new List<DateTime>();
        private int _consecutiveTimeouts;
        private int _consecutiveErrors;
        private int _failedReads;

        /// <summary>The snapshot can be stale by the time the caller reads it.</summary>
        public int ConsecutiveTimeouts
        {
            get { lock (_gate) { return _consecutiveTimeouts; } }
        }

        /// <summary>Supply timeout timestamps in UTC.</summary>
        public OcrRecoveryDecision RecordTimeout(DateTime utcNow)
        {
            lock (_gate)
            {
                _consecutiveTimeouts++;
                PruneLocked(utcNow);
                _timeouts.Add(utcNow);
                if (_timeouts.Count > MaxTrackedTimeouts)
                    _timeouts.RemoveRange(0, _timeouts.Count - MaxTrackedTimeouts);

                bool shouldRecover =
                    _consecutiveTimeouts >= ConsecutiveTimeoutsBeforeRecovery ||
                    _timeouts.Count >= WindowedTimeoutsBeforeRecovery;

                return new OcrRecoveryDecision(
                    shouldRecover, _consecutiveTimeouts, _timeouts.Count);
            }
        }

        public bool RecordError()
        {
            lock (_gate) { return ++_consecutiveErrors >= ErrorsBeforeRecovery; }
        }

        public TimeSpan NextPause(bool timedOut)
        {
            double[] steps = timedOut ? TimeoutPauseSeconds : ErrorPauseSeconds;
            lock (_gate)
            {
                int step = Math.Min(_failedReads, steps.Length - 1);
                _failedReads = step + 1;
                return TimeSpan.FromSeconds(steps[step]);
            }
        }

        /// <summary>
        /// A successful frame breaks the streak but cannot rule out intermittent stalls.
        /// </summary>
        public void RecordSuccess()
        {
            lock (_gate)
            {
                _consecutiveTimeouts = _consecutiveErrors = _failedReads = 0;
            }
        }

        /// <summary>Judge a rebuilt engine only on its own frames.</summary>
        public void Reset()
        {
            lock (_gate)
            {
                _consecutiveTimeouts = _consecutiveErrors = _failedReads = 0;
                _timeouts.Clear();
            }
        }

        public int CountTimeoutsInWindow(DateTime utcNow)
        {
            lock (_gate)
            {
                PruneLocked(utcNow);
                return _timeouts.Count;
            }
        }

        private void PruneLocked(DateTime utcNow)
        {
            DateTime cutoff = utcNow - RecoveryWindow;
            // Discard future timestamps after a backward clock adjustment.
            _timeouts.RemoveAll(t => t <= cutoff || t > utcNow);
        }
    }
}
