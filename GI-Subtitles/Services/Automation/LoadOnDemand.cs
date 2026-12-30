using System;

namespace GI_Subtitles.Services.Automation
{
    // The reader and the subtitles hold well over 1 GB. In the tray without a game that memory belongs to other programs.
    internal sealed class LoadOnDemand(bool waits)
    {
        // A game that crashed or was updated comes back within minutes.
        internal static readonly TimeSpan KeepAfterUse = TimeSpan.FromMinutes(10);

        private long _usedAt = long.MinValue;

        public bool Waits { get; private set; } = waits;

        /// <summary>True for the first need: load now.</summary>
        public bool Need(long nowMs)
        {
            _usedAt = nowMs;
            if (!Waits) return false;
            Waits = false;
            return true;
        }

        public bool Unused(long nowMs)
        {
            if (_usedAt == long.MinValue) _usedAt = nowMs;
            return !Waits && nowMs - _usedAt >= KeepAfterUse.TotalMilliseconds;
        }
    }
}
