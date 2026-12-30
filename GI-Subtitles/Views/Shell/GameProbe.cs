using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using GI_Subtitles.Services.Detection;

namespace GI_Subtitles.Views.Shell
{
    // Listing 850 processes took 85 ms. Prefer the foreground and cached processes before a full scan.
    // Run one probe at a time off the UI thread.
    public sealed class GameProbe
    {
        public static readonly TimeSpan FullScanInterval = TimeSpan.FromSeconds(5);

        private uint _gamePid;
        private DateTime _lastFullScanUtc = DateTime.MinValue;
        private string _namesKey;

        public readonly record struct Result(bool Running, bool Foreground);

        public uint GamePid => _gamePid;

        // Generic executables require a matching game window title.
        public Result Probe(IReadOnlyCollection<string> processNames, DateTime nowUtc, IReadOnlyCollection<string> requiredTitles = null)
        {
            if (processNames == null || processNames.Count == 0) return default;
            string key = string.Join("|", processNames) + "#" + (requiredTitles == null ? "" : string.Join("|", requiredTitles));
            if (!string.Equals(key, _namesKey, StringComparison.OrdinalIgnoreCase))
            {
                _namesKey = key;
                _gamePid = 0;
                _lastFullScanUtc = DateTime.MinValue;
            }
            IntPtr fg = GetForegroundWindow();
            uint fgPid = ProcessIdOf(fg);
            bool GameInFront() => fgPid != 0 && Matches(ImageNameOf(fgPid), processNames)
                                  && (requiredTitles == null || GameProcessMatch.TitleMatches(requiredTitles, TitleOf(fg)));

            if (_gamePid != 0)
            {
                bool? alive = IsAlive(_gamePid);
                // A live process under that id must still be the game:
                // Windows reuses the ids of exited processes.
                if (alive == true && ImageNameOf(_gamePid) is string image && !Matches(image, processNames)) alive = false;
                if (alive == true) return new Result(true, fgPid == _gamePid || GameInFront());
                if (alive == false) _gamePid = 0;
                // null: Windows will not open it (a protected process).
                // Trust the last listing until the next one is due.
                else if (nowUtc - _lastFullScanUtc < FullScanInterval) return new Result(true, fgPid == _gamePid);
            }

            if (GameInFront())
            {
                _gamePid = fgPid;
                return new Result(true, true);
            }

            if (nowUtc - _lastFullScanUtc < FullScanInterval) return default;
            _lastFullScanUtc = nowUtc;
            var pids = ListGameProcesses(processNames);
            if (requiredTitles != null && pids.Count > 0) pids = GameProcessMatch.WithTitledWindow(requiredTitles, pids);
            if (pids.Count == 0)
            {
                _gamePid = 0;
                return default;
            }
            if (_gamePid == 0 || !pids.Contains(_gamePid))
                foreach (uint pid in pids) { _gamePid = pid; break; }
            return new Result(true, pids.Contains(fgPid));
        }

        public static bool Matches(string imageName, IReadOnlyCollection<string> processNames)
        {
            if (string.IsNullOrEmpty(imageName)) return false;
            foreach (string n in processNames)
                if (!string.IsNullOrWhiteSpace(n) && string.Equals(n, imageName, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public static string ForegroundImageName()
        {
            uint pid = ProcessIdOf(GetForegroundWindow());
            return pid == 0 ? null : ImageNameOf(pid);
        }

        // Enumerate only if Windows withholds the process name
        // and the foreground title matches a game.
        public static string ForegroundGame(IReadOnlyCollection<GameRegionProfile> games)
        {
            IntPtr front = GetForegroundWindow();
            uint pid = ProcessIdOf(front);
            return pid == 0 ? null : GameOf(games, ImageNameOf(pid), TitleOf(front), () => NameFromList(pid));
        }

        internal static string GameOf(IReadOnlyCollection<GameRegionProfile> games, string imageName, string title, Func<string> listedName)
        {
            if (imageName == null)
            {
                bool gameTitle = false;
                foreach (var game in games) gameTitle |= GameProcessMatch.TitleMatches(game.WindowTitles, title);
                if (!gameTitle || (imageName = listedName()) == null) return null;
            }
            foreach (var game in games)
                if (GameProcessMatch.Matches(game, imageName, title)) return game.GameId;
            return null;
        }

        private static string NameFromList(uint pid)
        {
            try
            {
                using var process = Process.GetProcessById((int)pid);
                return process.ProcessName;
            }
            catch { return null; } // exited, or Windows will not say
        }

        private static HashSet<uint> ListGameProcesses(IReadOnlyCollection<string> processNames)
        {
            var pids = new HashSet<uint>();
            foreach (string name in processNames)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                Process[] processes = Array.Empty<Process>();
                try { processes = Process.GetProcessesByName(name); }
                catch { /* listing failed: treat as not running this round */ }
                foreach (var p in processes)
                {
                    try { pids.Add((uint)p.Id); }
                    catch { /* exited while listing */ }
                    finally { p.Dispose(); }
                }
            }
            return pids;
        }

        private static uint ProcessIdOf(IntPtr window)
        {
            if (window == IntPtr.Zero) return 0;
            GetWindowThreadProcessId(window, out uint pid);
            return pid;
        }

        private static string TitleOf(IntPtr window)
        {
            var sb = new StringBuilder(256);
            GetWindowText(window, sb, sb.Capacity);
            return sb.ToString();
        }

        private static string ImageNameOf(uint pid)
        {
            IntPtr h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? Path.GetFileNameWithoutExtension(sb.ToString()) : null;
            }
            finally
            {
                CloseHandle(h);
            }
        }

        /// <summary>True running, false exited, null when Windows will not open the process.</summary>
        private static bool? IsAlive(uint pid)
        {
            IntPtr h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (h == IntPtr.Zero) return Marshal.GetLastWin32Error() == ErrorInvalidParameter ? false : null;
            try
            {
                return GetExitCodeProcess(h, out uint code) ? code == StillActive : null;
            }
            finally
            {
                CloseHandle(h);
            }
        }

        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const uint StillActive = 259;
        private const int ErrorInvalidParameter = 87; // no such process

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder exeName, ref int size);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
    }
}
