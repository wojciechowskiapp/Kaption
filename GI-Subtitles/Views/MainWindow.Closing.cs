using System;
using System.Threading.Tasks;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Diagnostics;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Shutdown can precede initialization.
    // Velopack updates skip window events, so RegisterPlayerReport also saves the report.
    public partial class MainWindow
    {
        // A hung graphics driver must not block exit. Windows reclaims the process memory.
        private static readonly TimeSpan ReaderReleaseWait = TimeSpan.FromSeconds(1);

        internal const string ClosedLine = "Main window closed: the tray icon, the screen capture and the reader were let go.";

        protected override void OnClosed(EventArgs e) => CloseSteps.Run(
            // First, while everything the report asks about still stands.
            ("the last report", PlayerReportSender.Default.KeepForNextStart),
            ("timers", () => { OCRTimer?.Stop(); UITimer?.Stop(); }),
            ("the reading session", () => EndReadingSession("app exit")),
            ("the window's parts", () => base.OnClosed(e)),
            ("quick translate", CloseQuickTranslatePopup),
            ("the tray icon", () => notifyIcon?.Dispose()),
            ("the app window", () => data?.RealClose()),
            ("kept pictures", () => ResetOcrPipelineState(clearImageCaches: true)),
            ("screen capture", () => _captureBackend?.Dispose()),
            ("the reader", ReleaseReader),
            ("the log line", () => Logger.Log.Info(ClosedLine)));

        // Let an active read retain its reader so shutdown never waits for it.
        private void ReleaseReader()
        {
            if (data?.engine is not { } reader || reader.BusyFor != TimeSpan.Zero) return;
            if (!Task.Run(reader.Dispose).Wait(ReaderReleaseWait)) Logger.Log.Info("Closing: the reader is still being released.");
        }
    }
}
