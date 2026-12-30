using System;

namespace GI_Subtitles.Services.OCR
{
    /// <summary>
    /// Advance serially on the WPF dispatcher.
    /// Inject frame ratios and time so recorded frames replay deterministically.
    /// </summary>
    public sealed class OcrTriggerGate
    {
        /// <summary>
        /// Normalization makes this roughly 5% of lit glyph pixels regardless of padding.
        /// </summary>
        public const double DefaultChangeThreshold = 0.01;

        /// <summary>
        /// One stable 100 ms tick can fall inside a typewriter pause and
        /// flash a partial match. Require at least two.
        /// </summary>
        public const int MinStableFrames = 2;

        /// <summary>
        /// Empty reads may catch a fade-in.
        /// Retry without changing the baseline and let the caller apply the pause.
        /// </summary>
        public const int EmptyReadRetries = 2;

        public static readonly TimeSpan EmptyReadPause = TimeSpan.FromMilliseconds(500);

        private readonly double _changeThreshold;

        private int _consecutiveStableFrames;
        private DateTime _changedVsOcrSince = DateTime.MinValue;

        public OcrTriggerGate(double changeThreshold = DefaultChangeThreshold)
        {
            _changeThreshold = changeThreshold;
        }

        public int ConsecutiveStableFrames => _consecutiveStableFrames;

        /// <summary>DateTime.MinValue marks a frame that matches the baseline.</summary>
        public DateTime ChangedVsOcrSince => _changedVsOcrSince;

        /// <summary>
        /// Null means no sample. Positive infinity means incompatible
        /// dimensions or channels and counts as changed.
        /// </summary>
        public struct Inputs
        {
            /// <summary>Without a previous frame there is no evidence of motion.</summary>
            public double? ChangeVsPrevious;

            /// <summary>
            /// A missing baseline counts as changed so the first stable frame gets read.
            /// </summary>
            public double? ChangeVsOcrBaseline;

            /// <summary>
            /// An incomplete window cannot rule out typewriter animation. Treat it as unstable.
            /// </summary>
            public double? ChangeOverWindow;

            /// <summary>A single forward edge allows an earlier read.</summary>
            public bool HasSingleChainPrediction;

            public int StableFramesChain;

            public int StableFramesDefault;

            public double ForceOcrAfterSeconds;

            public DateTime NowUtc;
        }

        public struct Decision
        {
            /// <summary>
            /// The caller still enforces the minimum interval and prevents concurrent reads.
            /// </summary>
            public bool ReadyForOcr;

            public bool StableOverWindow;

            public bool EagerPreview;

            /// <summary>A forced read can sample unfinished typewriter text.</summary>
            public bool Forced;

            public bool ChangedVsOcr;

            /// <summary>The first divergence can trigger predictive display.</summary>
            public bool ChangedVsOcrJustStarted;

            public int ConsecutiveStableFrames;

            public int StableFramesNeeded;
        }

        /// <summary>
        /// Advance once per tick. NotifyOcrStarted belongs to actual dispatch
        /// and NotifyBaselineCommitted to frame replacement.
        /// </summary>
        public Decision Evaluate(in Inputs input)
        {
            bool isStableVsPrev = !input.ChangeVsPrevious.HasValue
                || input.ChangeVsPrevious.Value <= _changeThreshold;

            if (isStableVsPrev) _consecutiveStableFrames++;
            else _consecutiveStableFrames = 0;

            bool changedVsOcr = !input.ChangeVsOcrBaseline.HasValue
                || input.ChangeVsOcrBaseline.Value > _changeThreshold;

            bool isStableOverWindow = input.ChangeOverWindow.HasValue
                && input.ChangeOverWindow.Value <= _changeThreshold;

            bool justStarted = false;
            if (changedVsOcr)
            {
                if (_changedVsOcrSince == DateTime.MinValue)
                {
                    _changedVsOcrSince = input.NowUtc;
                    justStarted = true;
                }
            }
            else
            {
                _changedVsOcrSince = DateTime.MinValue;
            }

            int stableFramesNeeded = input.HasSingleChainPrediction
                ? Math.Max(MinStableFrames, input.StableFramesChain)
                : Math.Max(MinStableFrames, input.StableFramesDefault);

            bool readyForOcr = changedVsOcr
                && (isStableOverWindow || _consecutiveStableFrames >= stableFramesNeeded);

            bool forced = !readyForOcr
                && changedVsOcr
                && _changedVsOcrSince > DateTime.MinValue
                && (input.NowUtc - _changedVsOcrSince).TotalSeconds > input.ForceOcrAfterSeconds;

            if (forced) readyForOcr = true;

            return new Decision
            {
                ReadyForOcr = readyForOcr,
                StableOverWindow = isStableOverWindow,
                EagerPreview = readyForOcr && !isStableOverWindow && !forced,
                Forced = forced,
                ChangedVsOcr = changedVsOcr,
                ChangedVsOcrJustStarted = justStarted,
                ConsecutiveStableFrames = _consecutiveStableFrames,
                StableFramesNeeded = stableFramesNeeded,
            };
        }

        public void NotifyOcrStarted() => _consecutiveStableFrames = 0;

        public void NotifyBaselineCommitted() => _changedVsOcrSince = DateTime.MinValue;

        /// <summary>Reset on conversation end, OCR stop or region change.</summary>
        public void Reset()
        {
            _consecutiveStableFrames = 0;
            _changedVsOcrSince = DateTime.MinValue;
        }
    }
}
