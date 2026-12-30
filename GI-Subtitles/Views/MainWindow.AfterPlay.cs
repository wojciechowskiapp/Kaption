using System;
using System.Windows.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Guess;
using GI_Subtitles.Services.Notices;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// Counts the lines of a session for <see cref="AfterPlay"/>, and mentions its question about a note in the tray: once
    /// per question, never over the game or running subtitles. Start shows the same question until it is answered.
    /// </summary>
    public partial class MainWindow
    {
        private int _linesSinceStart;
        private DispatcherTimer _afterPlayRetry;

        private void InitAfterPlay()
        {
            _afterPlayRetry = new DispatcherTimer(DispatcherPriority.Background) { Interval = GuessNotifySettings.Schedule(null).GateRetry };
            _afterPlayRetry.Tick += (_, _) => SayAfterPlayInTray();
            AfterPlay.Default.Changed += ThinkOfTheTray;
            Closed += (_, _) =>
            {
                AfterPlay.Default.Changed -= ThinkOfTheTray;
                _afterPlayRetry.Stop();
            };
        }

        /// <summary>Subtitles stopped, from any path and any thread. At once on this window's own thread: Kaption may be closing.</summary>
        private void EndSessionForAfterPlay()
        {
            if (!Dispatcher.CheckAccess())
            {
                if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(EndSessionForAfterPlay));
                return;
            }
            int lines = _linesSinceStart;
            _linesSinceStart = 0;
            // Nobody knows what was answered while the settings cannot be read, and an answer would not be kept.
            if (Common.E2EMode.IsActive || Config.SettingsUnreadable) return;
            try { AfterPlay.Default.SessionEnded(lines); }
            catch (Exception ex) { Logger.Log.Warn($"After play: session not counted: {ex.Message}"); }
        }

        /// <summary>The tray waits for the timer: a player who has just stopped the subtitles, or is closing Kaption, hears nothing.</summary>
        private void ThinkOfTheTray()
        {
            if (AfterPlay.Default.NoticeOwed) _afterPlayRetry.Start();
            else SayAfterPlayInTray();
        }

        private void SayAfterPlayInTray()
        {
            var question = AfterPlay.Default;
            var now = DateTimeOffset.UtcNow;
            if (!question.NoticeOwed || data?.IsActive == true) // whoever is in Kaption's window sees it on Start
            {
                _afterPlayRetry.Stop();
                NoticeGate.Default.Withdraw(NoticeKind.HowWasIt);
                return;
            }
            var gate = NoticeGate.Default.Ask(NoticeKind.HowWasIt, true, false, now, () => NoticeScreen.Read(OCRTimer.IsEnabled));
            if (gate != NoticeGateResult.Show)
            {
                if (NoticeGate.IsWait(gate)) _afterPlayRetry.Start();
                else _afterPlayRetry.Stop(); // the day's notices are used up: Start keeps the question
                return;
            }
            if (notify?.ShowBalloonTip(LocalizedString("AfterPlay_Feedback_Title", "How were the subtitles?"),
                LocalizedString("AfterPlay_Feedback_Notice", "Click to tell us what works and what gets in the way."),
                onClick: () => data?.WriteNoteAfterPlay()) != true)
            {
                _afterPlayRetry.Start(); // Windows did not take it: the next tick tries again
                return;
            }
            _afterPlayRetry.Stop();
            question.NoticeSent();
            NoticeGate.Default.Shown(NoticeKind.HowWasIt, now);
            Logger.Log.Info("After play: the question was shown as a tray notice.");
        }
    }
}
