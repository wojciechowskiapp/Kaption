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

    internal static class GameForegroundClassifier
    {
        internal static ForegroundTarget Classify(
            uint foregroundPid,
            uint kaptionPid,
            string processName,
            bool isKnownGameProcessId,
            string windowTitle,
            GameRegionProfile profile,
            bool cloudSessionBypass,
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

            // Only an explicit choice for this session allows a cloud host
            // or title to stand in for the game process.
            if (cloudSessionBypass &&
                (IsKnownCloudHost(normalizedProcess, windowTitle) ||
                 profile?.WindowTitles?.Any(title => Contains(windowTitle, title)) == true))
            {
                return ForegroundTarget.Game;
            }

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

        private static bool IsKnownCloudHost(string processName, string windowTitle)
            => Contains(processName, "geforcenow") || Contains(windowTitle, "geforce now") ||
               Contains(processName, "boosteroid") || Contains(windowTitle, "boosteroid") ||
               Contains(windowTitle, "xbox cloud gaming") || Contains(windowTitle, "xcloud");

        private static bool Contains(string value, string expected)
            => !string.IsNullOrWhiteSpace(value) && !string.IsNullOrWhiteSpace(expected) &&
               value.IndexOf(expected, StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
