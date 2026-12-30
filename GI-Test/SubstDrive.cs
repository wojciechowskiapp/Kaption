using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace GI_Test
{
    internal interface IDosDevices
    {
        // Hold the letter's lock for the entire test. A failed acquisition returns null and a reason.
        IDisposable TryLock(string name, out string whyNot);

        // DefineDosDevice pushes onto the existing stack. Null indicates success.
        string Define(string name, string target);

        // Remove only the exact target even when another mapping covers it.
        bool Remove(string name, string target);

        // List the active target first.
        IReadOnlyList<string> Targets(string name);

        bool Opens(string name);
    }

    // Reserve a free drive letter under a per-letter lock. Other programs can still stack their own mappings.
    internal sealed class SubstDrive : IDisposable
    {
        private readonly IDosDevices _devices;
        // Removal must match the system's raw target path exactly.
        private readonly string _target;
        private IDisposable _letterLock;

        private SubstDrive(string name, string folder, IDosDevices devices, IDisposable letterLock)
        {
            Name = name;
            _target = TargetOf(folder);
            _devices = devices;
            _letterLock = letterLock;
        }

        public static IDosDevices Real { get; } = new NativeDosDevices();

        public string Name { get; }

        /// <summary>False once another process has mapped the letter over this one, or removed it.</summary>
        public bool IsOurs => string.Equals(_devices.Targets(Name).FirstOrDefault(), _target, StringComparison.OrdinalIgnoreCase);

        // Vary the starting letter by process to reduce contention.
        public static IReadOnlyList<char> FreeLetters(IDosDevices devices)
        {
            // A and B stay with floppy drives and C with the system, as subst users expect.
            var free = Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => (char)c).Where(l => devices.Targets(l + ":").Count == 0).ToList();
            int start = free.Count == 0 ? 0 : Environment.ProcessId % free.Count;
            return [.. free.Skip(start), .. free.Take(start)];
        }

        // Trust the result only while the mapping stays ours.
        // Retry another letter if a process outside the lock changed it.
        public static string RunOnHeldDrive(string folder, Action<string> checks, IDosDevices devices)
        {
            var skipped = new List<string>();
            foreach (char letter in FreeLetters(devices))
            {
                using SubstDrive drive = TryCreate(letter, folder, out string whyNot, devices);
                if (drive == null)
                {
                    skipped.Add($"{letter}: {whyNot}");
                    continue;
                }
                bool lost = false;
                try
                {
                    checks(drive.Name);
                }
                catch (Exception) when (!drive.IsOurs)
                {
                    // Restoring a lost mapping cannot validate a check that stopped midway.
                    lost = true;
                }
                if (!lost && drive.IsOurs) return null;
                skipped.Add($"{letter}: another process took the letter during the checks");
            }
            return skipped.Count == 0 ? "no letter is free" : string.Join("; ", skipped);
        }

        // Lock before checking availability and hold through disposal.
        public static SubstDrive TryCreate(char letter, string folder, out string whyNot, IDosDevices devices)
        {
            string name = letter + ":";
            IDisposable letterLock = devices.TryLock(name, out whyNot);
            if (letterLock == null) return null;
            var drive = new SubstDrive(name, folder, devices, letterLock);
            whyNot = devices.Targets(name).Count > 0 ? "the letter is in use" : devices.Define(name, drive._target);
            // DefineDosDevice stacks mappings even for an occupied letter.
            // Yield to other processes whether their mappings are above or below ours.
            whyNot ??= !(drive.IsOurs && devices.Targets(name).Count == 1) ? "another process took the letter at the same moment"
                : !devices.Opens(name) ? "the drive was defined but does not open"
                : null;
            if (whyNot == null) return drive;
            drive.Dispose();
            return null;
        }

        // Remove the exact mapping before releasing the lock.
        public void Dispose()
        {
            _devices.Remove(Name, _target);
            Interlocked.Exchange(ref _letterLock, null)?.Dispose();
        }

        internal static string TargetOf(string folder) => @"\??\" + Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

        private sealed class NativeDosDevices : IDosDevices
        {
            private const uint RawTargetPath = 0x1;        // DDD_RAW_TARGET_PATH
            private const uint RemoveDefinition = 0x2;     // DDD_REMOVE_DEFINITION
            private const uint ExactMatchOnRemove = 0x4;   // DDD_EXACT_MATCH_ON_REMOVE
            private const uint NoBroadcastSystem = 0x8;    // DDD_NO_BROADCAST_SYSTEM: no WM_DEVICECHANGE to every window
            private const int ErrorFileNotFound = 2;
            private const int MaxPath = 32_768;            // the longest extended-length path
            // Service accounts can use machine-wide letters. Share a global lock with desktop runs.
            private const string LockPrefix = @"Global\kaption-tests-drive-";

            public IDisposable TryLock(string name, out string whyNot)
            {
                Mutex mutex = null;
                try
                {
                    mutex = new Mutex(initiallyOwned: false, LockPrefix + name.TrimEnd(':'));
                    bool held;
                    try
                    {
                        held = mutex.WaitOne(0);
                    }
                    catch (AbandonedMutexException)
                    {
                        // Windows transfers an abandoned mutex to the waiting thread.
                        held = true;
                    }
                    if (held)
                    {
                        whyNot = null;
                        return new HeldMutex(mutex);
                    }
                    whyNot = "another test run is using the letter";
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
                {
                    whyNot = "the letter's lock cannot be taken: " + ex.Message;
                }
                mutex?.Dispose();
                return null;
            }

            public string Define(string name, string target) =>
                DefineDosDeviceW(RawTargetPath | NoBroadcastSystem, name, target)
                    ? null
                    : "DefineDosDevice: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;

            public bool Remove(string name, string target) =>
                DefineDosDeviceW(RawTargetPath | NoBroadcastSystem | RemoveDefinition | ExactMatchOnRemove, name, target);

            public IReadOnlyList<string> Targets(string name)
            {
                var buffer = new char[MaxPath];
                uint length = QueryDosDeviceW(name, buffer, (uint)buffer.Length);
                if (length == 0)
                {
                    int error = Marshal.GetLastWin32Error();
                    // Only a missing device proves the letter is free. Treat query errors as occupied.
                    return error == ErrorFileNotFound ? [] : ["?" + error];
                }
                // The mapping in effect, then the earlier ones it covers, each ended by a null.
                return new string(buffer, 0, (int)length).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            }

            public bool Opens(string name) => Directory.Exists(name + Path.DirectorySeparatorChar);

            // Release the mutex on the acquiring thread.
            private sealed class HeldMutex(Mutex mutex) : IDisposable
            {
                public void Dispose()
                {
                    mutex.ReleaseMutex();
                    mutex.Dispose();
                }
            }

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool DefineDosDeviceW(uint flags, string deviceName, string targetPath);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern uint QueryDosDeviceW(string deviceName, [Out] char[] targetPath, uint max);
        }
    }
}
