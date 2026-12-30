using System;
using System.Windows.Threading;
using GI_Subtitles.Services.Guess;
using GI_Subtitles.Services.Notices;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Server revocation stops reading.
    // Offer sign-in on Start and defer the tray notice during gameplay.
    public partial class MainWindow
    {
        private DispatcherTimer _signedOutNoticeRetry;
        private bool _signedOutNoticeOwed;

        internal void OnSignedOut()
        {
            ForceStopOcr();
            ForgetLinesOfTheLastAccount(sessionEnded: true);
            data?.UpdateDashboardStatus();
            _signedOutNoticeOwed = true;
            DeliverSignedOutNotice();
        }

        internal void OnSessionRefreshed()
        {
            ForgetLinesOfTheLastAccount(sessionEnded: false);
            if (App.LicenseService?.IsSignedOut == false && _signedOutNoticeOwed)
            {
                _signedOutNoticeOwed = false;
                _signedOutNoticeRetry?.Stop();
                NoticeGate.Default.Withdraw(NoticeKind.SignedOut);
            }
            data?.UpdateDashboardStatus();
        }

        private void DeliverSignedOutNotice()
        {
            if (data?.IsActive == true) _signedOutNoticeOwed = false;
            if (!_signedOutNoticeOwed)
            {
                _signedOutNoticeRetry?.Stop();
                NoticeGate.Default.Withdraw(NoticeKind.SignedOut);
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var gate = NoticeGate.Default.Ask(NoticeKind.SignedOut, true, false, now, () => NoticeScreen.Read(OCRTimer?.IsEnabled == true));
            if (NoticeGate.IsWait(gate))
            {
                AskForSignedOutNoticeAgain(gate.ToString());
                return;
            }
            // The refusal can come before this window has loaded
            // and made the tray icon: the notice is still owed then.
            if (gate == NoticeGateResult.Show && notify?.ShowBalloonTip(
                LocalizedString("SignedOut_Notice_Title", "Subtitles are off: you're signed out"),
                LocalizedString("SignedOut_Notice_Body", "Open Kaption and sign in again. It only takes a moment."),
                onClick: () => ShowStartPage()) != true)
            {
                AskForSignedOutNoticeAgain("no tray icon yet");
                return;
            }
            _signedOutNoticeOwed = false;
            _signedOutNoticeRetry?.Stop();
            if (gate != NoticeGateResult.Show) return;
            NoticeGate.Default.Shown(NoticeKind.SignedOut, now);
            Logger.Log.Info("Signed-out notice shown as a tray notice.");
        }

        private void AskForSignedOutNoticeAgain(string why)
        {
            if (_signedOutNoticeRetry == null)
            {
                _signedOutNoticeRetry = new DispatcherTimer(DispatcherPriority.Background) { Interval = GuessNotifySettings.Schedule(null).GateRetry };
                _signedOutNoticeRetry.Tick += (_, _) => DeliverSignedOutNotice();
                Closed += (_, _) => _signedOutNoticeRetry.Stop();
            }
            if (!_signedOutNoticeRetry.IsEnabled) Logger.Log.Info($"Signed-out notice waits ({why}); Start says it meanwhile.");
            _signedOutNoticeRetry.Start();
        }

        private bool _sessionQuestionOpen;

        // Recheck local expiry with the server
        // and resume the requested action only after renewal.
        private async void AskServerAboutSession(Action then)
        {
            if (_sessionQuestionOpen) return;
            _sessionQuestionOpen = true;
            bool active = false;
            try
            {
                var license = App.LicenseService;
                active = await license.ConfirmSessionAsync(App.SessionAnswerLimit);
                OnSessionRefreshed();
                if (!active && !license.IsSignedOut && !Dispatcher.HasShutdownStarted)
                {
                    bool clock = license.ClockLooksWrong;
                    ModernDialog.Info(this,
                        clock ? LocalizedString("shell_Card_Clock", "Check the date on this PC")
                              : LocalizedString("shell_Card_SessionCheck", "Kaption couldn't check your account"),
                        clock ? LocalizedString("Login_Error_Clock", "The date or time on this PC looks wrong, so Kaption can't connect safely. Set them right and try again.")
                              : LocalizedString("shell_Card_SessionCheck_Detail", "The last check was a while ago, so Kaption needs the internet for a moment. It keeps trying by itself."));
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Asking about the sign-in failed: {ex.Message}");
            }
            finally
            {
                _sessionQuestionOpen = false;
            }
            if (active && !Dispatcher.HasShutdownStarted) then?.Invoke();
        }

        // Auto-start may already have resumed translation. Replaying the toggle would stop it.
        private Action PressAgain(int hotkey) => () =>
        {
            bool handled = false;
            if (hotkey != HOTKEY_ID_1 || !OCRTimer.IsEnabled) WndProc(IntPtr.Zero, WM_HOTKEY, new IntPtr(hotkey), IntPtr.Zero, ref handled);
        };
    }
}
