using System;
using System.Runtime.InteropServices;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>
    /// A reload keeps the running stack alive while the next one is built, so it needs room for both. Measured on the
    /// biggest packs (Release, pack changed so the matcher index is built from scratch, the running dialogue context
    /// materialised): the GC heap peaks at 5.2 GB for Genshin (552k lines, 9.7 KB per line) and 3.8 GB for Star Rail
    /// (371k lines, 10.6 KB per line). When the PC has less free memory than that, the reload does not start and the
    /// change is applied by a restart instead (routed like any other restart prompt), rather than starving the game
    /// it runs beside.
    /// Record: .plan/in-progress/NO-RESTART-RELOAD.md, "Measured".
    /// </summary>
    internal static class ReloadMemoryGuard
    {
        /// <summary>Peak heap per dictionary line while a stack is built beside a running one (10.6 KB worst measured, rounded up).</summary>
        public const long BytesPerLine = 11 * 1024;

        /// <summary>Kept free beyond the build: the game's own growth, Windows' cache.</summary>
        public const long HeadroomBytes = 1024L * 1024 * 1024;

        public static bool Fits(long lines, long availableBytes) => availableBytes >= lines * BytesPerLine + HeadroomBytes;

        /// <summary>
        /// What a build can still take: the smaller of the free physical memory (standby cache counts as free) and the
        /// commit Windows will still grant (a capped page file leaves RAM free that cannot be committed). Zero when
        /// Windows does not say: the reload then stays out of the way.
        /// </summary>
        public static long AvailableBytes()
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref status)) return 0;
            return (long)Math.Min(status.AvailablePhysical, status.AvailablePageFile);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhysical;
            public ulong AvailablePhysical;
            public ulong TotalPageFile;
            public ulong AvailablePageFile;
            public ulong TotalVirtual;
            public ulong AvailableVirtual;
            public ulong AvailableExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
    }
}
