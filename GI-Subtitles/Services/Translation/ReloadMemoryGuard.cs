using System;

namespace GI_Subtitles.Services.Translation
{
    // A live reload needs both packs in memory.
    // Defer until restart if that would starve the game.
    internal static class ReloadMemoryGuard
    {
        /// <summary>Genshin took 1.5 KB a line on top of the running pack, its dialogue graph included (Kaption.DesktopE2E, E2E-Memory).</summary>
        public const long BytesPerLine = 2 * 1024;

        /// <summary>Reserve room for game growth and the Windows cache.</summary>
        public const long HeadroomBytes = 1024L * 1024 * 1024;

        public static bool Fits(long lines, long availableBytes) => availableBytes >= lines * BytesPerLine + HeadroomBytes;

        /// <summary>
        /// A capped page file can leave free RAM Windows cannot commit. Respect both limits, counting standby memory as free.
        /// If either limit is unavailable, skip live reload.
        /// </summary>
        public static long AvailableBytes() =>
            GI_Subtitles.Services.Diagnostics.SystemMemory.Read() is { } status ? (long)Math.Min(status.AvailablePhysical, status.AvailablePageFile) : 0;
    }
}
