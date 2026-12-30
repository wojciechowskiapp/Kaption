using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Services.Guess
{
    public enum GuessGateResult
    {
        Show,
        Disabled,
        ShownToday,
        Translating,
        GameInFront,
        WindowsBusy,
    }

    // Recheck the foreground and Windows notification state at delivery
    // because either may change after polling.
    public static class GuessNoticeGate
    {
        /// <summary>SHQueryUserNotificationState: the one state in which Windows accepts a notification.</summary>
        public const int QunsAcceptsNotifications = 5;

        /// <summary>The value the shim reports when Windows would not answer: treated as busy.</summary>
        public const int QunsUnknown = 0;

        public static GuessGateResult Check(bool enabled, string lastShownDay, string today, bool translating, bool gameInFront, int quns)
        {
            if (!enabled) return GuessGateResult.Disabled;
            if (!string.IsNullOrEmpty(lastShownDay) && string.Equals(lastShownDay, today, StringComparison.Ordinal)) return GuessGateResult.ShownToday;
            if (translating) return GuessGateResult.Translating;
            if (gameInFront) return GuessGateResult.GameInFront;
            // Wait for Windows to accept notifications. A deferred toast may lose its click action.
            if (quns != QunsAcceptsNotifications) return GuessGateResult.WindowsBusy;
            return GuessGateResult.Show;
        }

        public static bool CanShow(bool enabled, string lastShownDay, string today, bool translating, bool gameInFront, int quns) =>
            Check(enabled, lastShownDay, today, translating, gameInFront, quns) == GuessGateResult.Show;

        public static bool IsGameImage(string imageName, IEnumerable<IReadOnlyCollection<string>> processNames) =>
            !string.IsNullOrEmpty(imageName) && processNames != null && processNames.Any(names => names != null && GameProbe.Matches(imageName, names));

        // Treat a generic Unreal executable as a possible game.
        // A false positive only delays the notice.
        public static bool AnyGameInFront()
        {
            try
            {
                string image = GameProbe.ForegroundImageName();
                return IsGameImage(image, GameRegistry.Current.Profiles.Select(p => (IReadOnlyCollection<string>)(p.ProcessNames ?? Array.Empty<string>())));
            }
            catch
            {
                return true; // could not tell: wait rather than risk showing over a game
            }
        }

        public static int QueryNotificationState()
        {
            try
            {
                return SHQueryUserNotificationState(out int state) == 0 ? state : QunsUnknown;
            }
            catch
            {
                return QunsUnknown;
            }
        }

        [DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out int state);
    }
}
