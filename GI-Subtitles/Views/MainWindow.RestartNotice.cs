using System;
using System.Windows.Threading;
using GI_Subtitles.Services.Guess;
using GI_Subtitles.Services.Notices;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Defer restart dialogs during play.
    // The single tray reminder shares the daily notice limit.
    public partial class MainWindow
    {
        private DispatcherTimer _restartNoticeRetry;

        private void InitRestartNotice()
        {
            _restartNoticeRetry = new DispatcherTimer(DispatcherPriority.Background) { Interval = GuessNotifySettings.Schedule(null).GateRetry };
            _restartNoticeRetry.Tick += (_, _) => DeliverRestartNotice();
            AppRestartPrompt.Router.Changed += OnRestartRequestRaised;
            Closed += (_, _) =>
            {
                AppRestartPrompt.Router.Changed -= OnRestartRequestRaised;
                _restartNoticeRetry.Stop();
            };
            DeliverRestartNotice();
        }

        // Requests can arrive on any thread. BeginInvoke tolerates dispatcher shutdown.
        private void OnRestartRequestRaised()
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(DeliverRestartNotice));
        }

        private void DeliverRestartNotice()
        {
            var router = AppRestartPrompt.Router;
            var request = router.Pending;
            // Only a request whose dialog is still held back needs
            // a notice: the player has seen any other.
            if (request == null || request.NoticeSent || !router.DialogOwed)
            {
                _restartNoticeRetry.Stop();
                NoticeGate.Default.Withdraw(NoticeKind.RestartToApply);
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var gate = NoticeGate.Default.Ask(NoticeKind.RestartToApply, true, false, now, () => NoticeScreen.Read(OCRTimer.IsEnabled));
            if (gate != NoticeGateResult.Show)
            {
                if (NoticeGate.IsWait(gate))
                {
                    if (!_restartNoticeRetry.IsEnabled)
                    {
                        Logger.Log.Info($"Restart notice waits ({gate}); Start shows the request meanwhile.");
                        _restartNoticeRetry.Start();
                    }
                    return;
                }
                // The day's cap is reached (or the kind is off): Start
                // keeps the request, no notice follows.
                request.NoticeSent = true;
                _restartNoticeRetry.Stop();
                return;
            }

            request.NoticeSent = true;
            _restartNoticeRetry.Stop();
            notify?.ShowBalloonTip(
                LocalizedString("Restart_Notice_Title", "Kaption is waiting for a restart"),
                LocalizedString("Restart_Notice_Body", "A change is ready to apply. Open Kaption when you are done playing."),
                onClick: ShowSettingsForRestart);
            NoticeGate.Default.Shown(NoticeKind.RestartToApply, now);
            Logger.Log.Info("Restart notice shown as a tray notice.");
        }

        internal bool ShowStartPage()
        {
            if (data == null) return false;
            data.ShowStartPage();
            return true;
        }

        private void ShowSettingsForRestart()
        {
            try
            {
                if (data == null) return;
                if (!data.IsVisible) data.Show();
                data.Activate();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Restart notice: could not open Kaption: {ex.Message}");
            }
        }
    }
}
