using System;
using System.Linq;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Diagnostics;

namespace GI_Subtitles.Services.OCR
{
    // A row-width session saves about 50 ms on a long row but can cost 0.4 GB of shared RAM.
    internal static class OcrSessionMemory
    {
        // At 80% load an 8 GB PC has 1.6 GB free. Even the largest session stays near 85%, below the 90% swap threshold.
        // Larger PCs with dedicated GPUs can use the higher limit for their usual widths.
        internal const uint MaxLoadPercent = 80;

        // Include the primary session in the low-memory limit.
        internal const int SmallPcSessions = 4;

        // Use 11 GB because Windows reports less than the installed 12 GB.
        private const ulong SmallPcBytes = 11UL << 30;

        // Shared GPUs report a few hundred MB of dedicated memory.
        // Small gaming cards report about 2 GB.
        private const ulong OwnMemoryMb = 1900;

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
