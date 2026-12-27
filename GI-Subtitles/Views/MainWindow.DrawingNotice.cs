using System;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// The two tray lines about windows that Windows stopped drawing (Services/Startup/DrawingRecovery.cs). Both say what is
    /// happening right now, with the game in front, so like the reader's switch to the processor they do not wait at
    /// NoticeGate. The tray icon is not WPF: it still works when the windows do not.
    /// </summary>
    public partial class MainWindow
    {
        /// <summary>This copy was started because the last one's windows had stopped.</summary>
        internal void SayWindowsAreBack() => notify?.ShowBalloonTip(
            LocalizedString("Notice_DrawingBack_Title", "Kaption started itself again"),
            LocalizedString("Notice_DrawingBack_Body",
                "Windows had stopped drawing its windows. Your settings are as they were. If subtitles don't come back, open Kaption and click Start translating."));

        /// <summary>False when there is no tray icon to say it from.</summary>
        internal bool SayWindowsStopped(Action startAgain) => notify?.ShowBalloonTip(
            LocalizedString("Notice_DrawingStopped_Title", "Subtitles have stopped"),
            LocalizedString("Notice_DrawingStopped_Body",
                "Windows has stopped drawing Kaption's windows again. Click here to start Kaption once more. If it keeps happening, restart your PC."),
            onClick: startAgain) == true;
    }
}
