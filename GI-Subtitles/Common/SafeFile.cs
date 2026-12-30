using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace GI_Subtitles.Common
{
    internal static class SafeFile
    {
        private const int SharingViolation = unchecked((int)0x80070020);
        private const int LockViolation = unchecked((int)0x80070021);
        private const int HandleDiskFull = unchecked((int)0x80070027);
        private const int DiskFull = unchecked((int)0x80070070);

        public static bool IsDiskFull(Exception ex) => Any(ex, e => e is IOException && e.HResult is DiskFull or HandleDiskFull);

        // A sharing or access failure says nothing about file corruption.
        public static bool IsHeld(Exception ex) =>
            Any(ex, e => e is UnauthorizedAccessException || (e is IOException && e.HResult is SharingViolation or LockViolation));

        internal static bool Any(Exception ex, Func<Exception, bool> test)
        {
            for (Exception cur = ex; cur != null; cur = cur.InnerException)
                if (test(cur)) return true;
            return false;
        }

        // Zero also means the available space could not be determined.
        public static long MissingBytes(string dir, long needed)
        {
            while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
            return !string.IsNullOrEmpty(dir) && GetDiskFreeSpaceExW(dir, out ulong free, IntPtr.Zero, IntPtr.Zero)
                ? Math.Max(0, needed - (long)Math.Min(free, long.MaxValue)) : 0;
        }

        // Query the folder because a junction can point to another disk.
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetDiskFreeSpaceExW(string folder, out ulong freeToCaller, IntPtr total, IntPtr free);

        public static void RequireRoom(string dir, long needed)
        {
            long missing = MissingBytes(dir, needed);
            if (missing > 0) throw new NoRoomException(missing);
        }

        public static long MissingOr(Exception ex, string dir, long needed, long atLeast)
        {
            for (Exception cur = ex; cur != null; cur = cur.InnerException)
                if (cur is NoRoomException known) return known.Missing;
            long now = MissingBytes(dir, needed);
            return now > 0 ? now : atLeast;
        }

        private sealed class NoRoomException : IOException
        {
            public NoRoomException(long missing) : base("There is not enough space on the disk.", DiskFull) => Missing = missing;
            public long Missing { get; }
        }

        /// <summary>One rename over the old file, so a crash leaves the old or the new one, never neither. Waits up to six seconds for a reader or a virus scanner: Windows refuses to replace an open file. A read-only file fails at once.</summary>
        public static void Replace(string tmp, string final)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tmp, final, overwrite: true);
                    return;
                }
                catch (Exception ex) when (attempt < 6 && IsHeld(ex) && !IsReadOnly(final))
                {
                    Thread.Sleep(100 << attempt);
                }
            }
        }

        private static bool IsReadOnly(string path) => new FileInfo(path) is { Exists: true, IsReadOnly: true };

        public static void WriteAllText(string path, string text)
        {
            string tmp = path + ".tmp";
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(new System.Text.UTF8Encoding(false).GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            Replace(tmp, path);
        }

        // The caller's read reports any error that persists after the wait.
        public static void WaitUntilReadable(string path)
        {
            for (int waited = 0; waited < 2000; waited += 200)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    return;
                }
                catch (Exception ex) when (IsHeld(ex)) { Thread.Sleep(200); }
                catch (IOException) { return; }
            }
        }
    }
}
