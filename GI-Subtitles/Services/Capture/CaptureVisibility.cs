using GI_Subtitles.Core.Config;

namespace GI_Subtitles.Services.Capture
{
    public enum WindowsHideAnswer
    {
        NotAsked,
        Hidden,
        Refused,
        StillHidden,
    }

    public enum CaptureStatus
    {
        Unknown,
        Shown,
        Hidden,
        ShownWindowsRefused,
        /// <summary>
        /// If Windows fails to undo hiding, recordings can miss subtitles until restart.
        /// </summary>
        HiddenWindowsRefused,
    }

    /// <summary>Why subtitles cannot stay on the game's dialogue. The red warning says it.</summary>
    public enum OnTextRefusal
    {
        None,
        Recordings,
        OtherScreen,
        OtherReader,
        SeesItself,
        Unsure,
    }

    public static class CaptureVisibility
    {
        public const string ShowInRecordingsKey = "ShowInRecordings";

        /// <summary>
        /// OBS display capture also uses Desktop Duplication.
        /// Excluding the overlay would hide it from recordings.
        /// </summary>
        public static bool LeavesOutOfDuplication(bool onText, bool showInRecordings) => onText && !showInRecordings;

        /// <summary>
        /// Subtitles on the dialogue are a fault only once they are read as dialogue. Nothing is read while the app is stopped
        /// or while the check is still to give its answer.
        /// </summary>
        public static bool OverlapIntended(bool showInRecordings, bool reading, bool undecided, bool proven) =>
            !showInRecordings && (!reading || undecided || proven);

        public static OnTextRefusal WhyNotOnText(bool showInRecordings, OverlayReadState state, bool undecided, bool otherScreen, bool otherReader)
        {
            if (showInRecordings) return OnTextRefusal.Recordings;
            if (undecided || state == OverlayReadState.OutOfFrame) return OnTextRefusal.None;
            if (state == OverlayReadState.Unknown) return OnTextRefusal.Unsure;
            return otherScreen ? OnTextRefusal.OtherScreen : otherReader ? OnTextRefusal.OtherReader : OnTextRefusal.SeesItself;
        }

        public const bool DefaultShowInRecordings = false;

        /// <summary>
        /// Keep masking until Windows has composed a new frame without the overlay.
        /// </summary>
        public const int HideSettleMs = 500;

        public static bool ShowInRecordings =>
            Resolve(Config.Has(ShowInRecordingsKey) ? Config.Get(ShowInRecordingsKey, DefaultShowInRecordings) : null);

        public static bool Resolve(bool? saved) => saved ?? DefaultShowInRecordings;

        public static bool AsksWindowsToHide(bool showInRecordings) => !showInRecordings;

        public static bool MasksOverlay(bool showInRecordings, WindowsHideAnswer answer, bool backendHonoursHiding) =>
            showInRecordings || answer != WindowsHideAnswer.Hidden || !backendHonoursHiding;

        /// <summary>
        /// A failed request to restore visibility matters only
        /// if Windows previously hid the window.
        /// </summary>
        public static WindowsHideAnswer AfterAskingToShow(bool windowsAccepted, WindowsHideAnswer before) =>
            !windowsAccepted && before is WindowsHideAnswer.Hidden or WindowsHideAnswer.StillHidden
                ? WindowsHideAnswer.StillHidden
                : WindowsHideAnswer.NotAsked;

        public static CaptureStatus Status(bool showInRecordings, WindowsHideAnswer answer)
        {
            if (showInRecordings)
                return answer == WindowsHideAnswer.StillHidden ? CaptureStatus.HiddenWindowsRefused : CaptureStatus.Shown;
            return answer switch
            {
                WindowsHideAnswer.Hidden => CaptureStatus.Hidden,
                WindowsHideAnswer.Refused => CaptureStatus.ShownWindowsRefused,
                _ => CaptureStatus.Unknown,
            };
        }

        public static string StatusKey(CaptureStatus status) => status switch
        {
            CaptureStatus.Shown => "look_Recording_Status_Shown",
            CaptureStatus.Hidden => "look_Recording_Status_Hidden",
            CaptureStatus.ShownWindowsRefused => "look_Recording_Status_Refused",
            CaptureStatus.HiddenWindowsRefused => "look_Recording_Status_StillHidden",
            _ => null,
        };

        public static string StatusFallback(CaptureStatus status) => status switch
        {
            CaptureStatus.Shown => "Visible to screen capture. OBS game capture shows only the game: use display capture.",
            CaptureStatus.Hidden => "Hidden from recordings, streams and screenshots on this PC.",
            CaptureStatus.ShownWindowsRefused => "Windows can't hide the subtitles on this PC, so screen capture still shows them.",
            CaptureStatus.HiddenWindowsRefused => "Windows didn't let the subtitles back into screen capture. Restart Kaption to show them.",
            _ => null,
        };
    }
}
