using System;
using System.Runtime;

namespace GI_Subtitles.Core.Runtime
{
    // Limit low-latency GC to one OCR tick.
    // Deferring blocking Gen2 collections for longer increases memory use.
    internal readonly struct LatencyModeScope : IDisposable
    {
        private readonly GCLatencyMode _previous;
        private readonly bool _applied;

        public LatencyModeScope(GCLatencyMode mode)
        {
            _previous = GCSettings.LatencyMode;
            // Nested scopes should leave the outer mode alone.
            if (_previous == mode)
            {
                _applied = false;
            }
            else
            {
                GCSettings.LatencyMode = mode;
                _applied = true;
            }
        }

        public static LatencyModeScope SustainedLowLatency()
        {
            return new LatencyModeScope(GCLatencyMode.SustainedLowLatency);
        }

        public void Dispose()
        {
            if (_applied)
            {
                GCSettings.LatencyMode = _previous;
            }
        }
    }
}
