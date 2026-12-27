using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace GI_Subtitles.Common
{
    /// <summary>Swapping a finished file into place, and telling a full disk or a held file from a broken one.</summary>
    internal static class SafeFile
    {
        private const int SharingViolation = unchecked((int)0x80070020);
        private const int LockViolation = unchecked((int)0x80070021);
        private const int HandleDiskFull = unchecked((int)0x80070027);
        private const int DiskFull = unchecked((int)0x80070070);

        public static bool IsDiskFull(Exception ex) => Any(ex, e => e is IOException && e.HResult is DiskFull or HandleDiskFull);

        /// <summary>Another program holds the file, or Windows refuses it: nothing about the content is known.</summary>
        public static bool IsHeld(Exception ex) =>
            Any(ex, e => e is UnauthorizedAccessException || (e is IOException && e.HResult is SharingViolation or LockViolation));

        internal static bool Any(Exception ex, Func<Exception, bool> test)
        {
            for (Exception cur = ex; cur != null; cur = cur.InnerException)
                if (test(cur)) return true;
            return false;
        }

        /// <summary>How much more free space <paramref name="needed"/> bytes in <paramref name="dir"/> take; 0 when they fit or nobody can tell.</summary>
        public static long MissingBytes(string dir, long needed)
        {
            while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
            return !string.IsNullOrEmpty(dir) && GetDiskFreeSpaceExW(dir, out ulong free, IntPtr.Zero, IntPtr.Zero)
                ? Math.Max(0, needed - (long)Math.Min(free, long.MaxValue)) : 0;
        }

        /// <summary>Asks about the folder, not its drive letter: a data folder moved through a junction is on another disk.</summary>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetDiskFreeSpaceExW(string folder, out ulong freeToCaller, IntPtr total, IntPtr free);

        public static void RequireRoom(string dir, long needed)
        {
            long missing = MissingBytes(dir, needed);
            if (missing > 0) throw new NoRoomException(missing);
        }

        /// <summary>What a full disk still needs: the check's own figure, else measured now, else <paramref name="atLeast"/>.</summary>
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

        /// <summary>One rename over the old file, so a crash leaves the old or the new one, never neither. Retries a scanner's short hold.</summary>
        public static void Replace(string tmp, string final)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tmp, final, overwrite: true);
                    return;
                }
                catch (Exception ex) when (attempt < 3 && IsHeld(ex))
                {
                    Thread.Sleep(100 << attempt);
                }
            }
        }

        /// <summary>Writes text beside <paramref name="path"/>, on the disk itself, then swaps it in.</summary>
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

        /// <summary>Waits up to about two seconds for a file another program holds. The caller's own read reports what is left.</summary>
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
