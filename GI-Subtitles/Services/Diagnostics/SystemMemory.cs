using System;
using System.Runtime.InteropServices;

namespace GI_Subtitles.Services.Diagnostics
{
    public readonly record struct MemoryStatus(ulong TotalPhysical, ulong AvailablePhysical, ulong AvailablePageFile, uint LoadPercent);

    public static class SystemMemory
    {
        public static MemoryStatus? Read()
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref status)) return null;
            return new MemoryStatus(status.TotalPhysical, status.AvailablePhysical, status.AvailablePageFile, status.MemoryLoad);
        }

        /// <summary>Over 90 % in use: whatever is slow now may be slow because Windows is swapping.</summary>
        public static bool NearlyFull => Read() is { LoadPercent: > 90 };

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
