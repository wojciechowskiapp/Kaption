using System;
using System.Linq;

namespace GI_Subtitles.Services.Detection
{
    // Browsers can show the game's title and shell windows can have none.
    // Decide capture and visibility separately.
    internal enum ForegroundTarget
    {
        Game,
        Kaption,
        Other,
    }

    // "Continue anyway": a film or a stream, in a window whose name says nothing about the game. The first window that
    // shows a line of the game is the one to read: until then a launcher or a folder may be on the way to it.
    internal sealed class PlaybackWindow
    {
        private static string Key(string game) => $"PlaybackAccepted.{game}";

        internal static bool Accepted(string game, DateOnly day) => Core.Config.Config.Get(Key(game), -1) == day.DayNumber;
        internal static void Remember(string game, DateOnly day) => Core.Config.Config.Set(Key(game), day.DayNumber);

        internal nint Handle { get; private set; }
        private uint _pid;

        internal bool StillOpen(uint owner) => Handle == 0 || owner == _pid;

        internal void LineRead(nint window, uint pid)
        {
            if (Handle == 0 && window != 0 && pid != 0) (Handle, _pid) = (window, pid);
        }

        internal ForegroundTarget Observe(nint window, uint pid, string windowClass)
        {
            bool reads = Handle != 0 ? window == Handle && pid == _pid
                : pid != 0 && windowClass is not (null or "" or "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd");
            return reads ? ForegroundTarget.Game : ForegroundTarget.Other;
        }
    }

    internal static class GameForegroundClassifier
    {
        internal static ForegroundTarget Classify(
            uint foregroundPid,
            uint kaptionPid,
            string processName,
            bool isKnownGameProcessId,
            string windowTitle,
            GameRegionProfile profile,
            bool developmentBypass)
        {
            if (foregroundPid != 0 && foregroundPid == kaptionPid)
                return ForegroundTarget.Kaption;

            if (developmentBypass)
                return ForegroundTarget.Game;

            string normalizedProcess = NormalizeProcessName(processName);
            // Elevated games may deny name lookup.
            // Only then trust the start gate's PID, since Windows can reuse it.
            if (isKnownGameProcessId && string.IsNullOrEmpty(normalizedProcess))
                return ForegroundTarget.Game;
            if (isKnownGameProcessId && GameProcessMatch.NameMatches(profile, normalizedProcess))
                return ForegroundTarget.Game;
            // Generic engine executables also need the game's foreground title.
            if (GameProcessMatch.Matches(profile, normalizedProcess, windowTitle))
                return ForegroundTarget.Game;

            // Custom games without registered processes rely on title matching.
            bool hasRegisteredProcesses = profile?.ProcessNames?.Any(name => !string.IsNullOrWhiteSpace(name)) == true;
            if (!hasRegisteredProcesses &&
                profile?.WindowTitles?.Any(title => Contains(windowTitle, title)) == true)
            {
                return ForegroundTarget.Game;
            }

            return ForegroundTarget.Other;
        }

        private static string NormalizeProcessName(string processName)
        {
            string value = (processName ?? string.Empty).Trim();
            return value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? value.Substring(0, value.Length - 4)
                : value;
        }

        private static bool Contains(string value, string expected)
            => !string.IsNullOrWhiteSpace(value) && !string.IsNullOrWhiteSpace(expected) &&
               value.IndexOf(expected, StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
