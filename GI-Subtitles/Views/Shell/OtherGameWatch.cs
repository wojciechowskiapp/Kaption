using System;

namespace GI_Subtitles.Views.Shell
{
    // A session loads one game's reader and pack.
    // Switch only after the loaded game exits and another stays in front.
    public sealed class OtherGameWatch
    {
        // About four seconds of foreground time filters out launcher flashes and Alt+Tab.
        public const int LooksInARow = 3;

        private string _tried;
        private string _seen;
        private int _looks;

        // A failed save can relaunch with the old game.
        // Remember the attempted switch to prevent a restart loop.
        public OtherGameWatch(string switchedTo) => _tried = switchedTo;

        // Restart only when enabled and no player work would be lost.
        public string Look(string loaded, string front, bool loadedRuns, bool mayRestart)
        {
            bool other = !string.IsNullOrEmpty(front) && !string.Equals(front, loaded, StringComparison.OrdinalIgnoreCase);
            if (loadedRuns || (!other && !string.IsNullOrEmpty(front))) _tried = null;
            if (!other || loadedRuns)
            {
                _seen = null;
                _looks = 0;
                return null;
            }
            if (!string.Equals(front, _seen, StringComparison.OrdinalIgnoreCase))
            {
                _seen = front;
                _looks = 0;
            }
            _looks++;
            // The looks keep counting while a restart may not happen,
            // so it follows at once when it may.
            if (_looks < LooksInARow || !mayRestart || string.Equals(front, _tried, StringComparison.OrdinalIgnoreCase)) return null;
            _tried = front; // Do not retry every tick if Windows fails to launch the new copy.
            return front;
        }
    }
}
