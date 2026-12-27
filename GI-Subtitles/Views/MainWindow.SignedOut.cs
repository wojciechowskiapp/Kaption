using System;
using System.Windows.Threading;
using GI_Subtitles.Services.Guess;
using GI_Subtitles.Services.Notices;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// The server ended the sign-in while Kaption runs (the PC was removed on the site): reading stops, Start offers the
    /// sign-in, and one tray notice says so through the notice gate, so never over a game.
    /// </summary>
    public partial class MainWindow
    {
        private DispatcherTimer _signedOutNoticeRetry;
        private bool _signedOutNoticeOwed;

        internal void OnSignedOut()
        {
            ForceStopOcr();
            data?.UpdateDashboardStatus();
            _signedOutNoticeOwed = true;
            DeliverSignedOutNotice();
        }

        /// <summary>A sign-in was renewed or a new one was made: Start shows it, and auto-start's own watch goes on from there.</summary>
        internal void OnSessionRefreshed()
        {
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
            // The player is looking at Kaption's own window: Start says it there.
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
            // The refusal can come before this window has loaded and made the tray icon: the notice is still owed then.
            if (gate == NoticeGateResult.Show && notify?.ShowBalloonTip(
                LocalizedString("SignedOut_Notice_Title", "Subtitles are off: you're signed out"),
                LocalizedString("SignedOut_Notice_Body", "Open Kaption and sign in again. It only takes a moment."),
                onClick: () => ShowStartPage()) != true)
            {
                AskForSignedOutNoticeAgain("no tray icon yet");
                return;
            }
            // Shown now, or the player switched these notices off and Start keeps saying it.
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

        /// <summary>
        /// The player pressed Start (or Ctrl+Q) with a sign-in this PC counts as over: ask the server once more, and say
        /// what is wrong only when it does not answer. A refusal ends in <see cref="OnSignedOut"/>.
        /// </summary>
        /// <param name="then">What the player asked for: done once the server has renewed the sign-in.</param>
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

        /// <summary>
        /// The same key once more. The start key only while nothing reads: auto-start may have been faster, and the key
        /// would stop it. A player who left the game meanwhile is caught by the check for stale keys.
        /// </summary>
        private Action PressAgain(int hotkey) => () =>
        {
            bool handled = false;
            if (hotkey != HOTKEY_ID_1 || !OCRTimer.IsEnabled) WndProc(IntPtr.Zero, WM_HOTKEY, new IntPtr(hotkey), IntPtr.Zero, ref handled);
        };
    }
}
