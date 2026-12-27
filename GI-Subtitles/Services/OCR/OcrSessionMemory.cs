using System;
using System.Linq;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Diagnostics;

namespace GI_Subtitles.Services.OCR
{
    /// <summary>
    /// Whether the reader may take memory for one more row width. A session saves about 50 ms on a long row and costs
    /// up to 0.4 GB where the graphics chip shares the RAM, which the game needs more.
    /// </summary>
    internal static class OcrSessionMemory
    {
        /// <summary>
        /// No new session above this load. On 8 GB it leaves the game 1.6 GB, and the dearest session ends near 85 %,
        /// below the 90 % where <see cref="SystemMemory.NearlyFull"/> expects swapping. A bigger PC with a card of its own
        /// has room above it for the widths it always had: those stop at that 90 %.
        /// </summary>
        internal const uint MaxLoadPercent = 80;

        /// <summary>All sessions on a small PC, the first one included: as many fast widths as every PC had before.</summary>
        internal const int SmallPcSessions = 4;

        /// <summary>Less RAM is a small PC. 11, not 12: Windows reports less than is installed.</summary>
        private const ulong SmallPcBytes = 11UL << 30;

        /// <summary>A chip that shares the RAM reports a few hundred MB of its own, the smallest gaming card 2 GB.</summary>
        private const ulong OwnMemoryMb = 1900;

        /// <summary>The engine's question for the graphics card it runs on; the card is looked up once, here.</summary>
        internal static Func<int, bool> RuleFor(int gpuId)
        {
            bool sharesRam = !DxgiScreenCapture.EnumerateAdapters().Any(a => a.Index == gpuId && a.DedicatedMb >= OwnMemoryMb);
            return sessions => HasRoom(sessions, SystemMemory.Read(), sharesRam);
        }

        internal static bool HasRoom(int sessions, MemoryStatus? now, bool sharesRam) =>
            now is { } memory && (!sharesRam && memory.TotalPhysical >= SmallPcBytes
                ? memory.LoadPercent <= MaxLoadPercent || (sessions < SmallPcSessions && memory.LoadPercent <= 90)
                : memory.LoadPercent <= MaxLoadPercent && sessions < SmallPcSessions);
    }
}
