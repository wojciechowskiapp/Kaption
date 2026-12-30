using System;

namespace GI_Subtitles.Views
{
    // The native tray still works when WPF stops drawing.
    // Immediate recovery messages bypass NoticeGate.
    public partial class MainWindow
    {
        internal void SayWindowsAreBack() => notify?.ShowBalloonTip(
            LocalizedString("Notice_DrawingBack_Title", "Kaption started itself again"),
            LocalizedString("Notice_DrawingBack_Body",
                "Windows had stopped drawing its windows. Your settings are as they were. If subtitles don't come back, open Kaption and click Start translating."));

        internal bool SayWindowsStopped(Action startAgain) => notify?.ShowBalloonTip(
            LocalizedString("Notice_DrawingStopped_Title", "Subtitles have stopped"),
            LocalizedString("Notice_DrawingStopped_Body",
                "Windows has stopped drawing Kaption's windows again. Click here to start Kaption once more. If it keeps happening, restart your PC."),
            onClick: startAgain) == true;
    }
}
