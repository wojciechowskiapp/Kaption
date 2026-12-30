using System;
using System.Globalization;
using System.Windows.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Hints;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Use session counters outside the capture path.
    // Explain a missing line once, in the game or through the tray.
    public partial class SettingsWindow
    {
        // The first line permanently clears the setup flag.
        public const string FirstLinePendingKey = "Ui.FirstLinePending";

        private static readonly TimeSpan SessionCheckInterval = TimeSpan.FromSeconds(1);

        public Func<SessionEvidenceSnapshot> GetSessionEvidence;
        public Func<bool, string> DescribeDialogueAreaAtStop;
        private bool _checkRaisedThisRun;
        // Cloud sessions and the developer bypass have no local window to check for fullscreen.
        public Func<bool> HasLocalGameWindow;
        public Func<SessionCheckKind, double, HintCheckAnswer> AskHintCard;

        private SessionCheckState _sessionCheck;
        private bool _firstLineShown, _wasTranslating;
        // Using a check's action silences further warnings until translation restarts.
        private bool _checkBalloonsMuted;
        private DispatcherTimer _sessionCheckTicker;
        // Limit each balloon to once per launch, even across translation sessions.
        private int _checkBalloonsShown;
        private CheckWait? _checkWait;

        // Fullscreen prevents drawing regardless of the Start card.
        // Other hints must match the issue Start actually shows.
        internal SessionCheckKind SessionCheckNow =>
            _sessionCheck.Kind == SessionCheckKind.FullScreen ? SessionCheckKind.FullScreen
            : _cardState == null ? SessionCheckKind.None : StartCardModel.SessionCheckOf(_cardState.Kind);

        private SessionCheckState NextSessionCheck(bool translating)
        {
            var evidence = GetSessionEvidence?.Invoke() ?? default;
            var context = new SessionCheckContext(translating, HasLocalGameWindow?.Invoke() ?? true, Config.Get(FirstLinePendingKey, false));
            return SessionCheckModel.Next(_sessionCheck, evidence, SessionCheckThresholds.From(GameRegionProfile.ForCurrentGame()), context);
        }

        private SessionCheckKind AdvanceSessionCheck(bool translating)
        {
            if (_wasTranslating && !translating)
            {
                _firstLineShown = false;
                _checkBalloonsMuted = false;
                string area = DescribeDialogueAreaAtStop?.Invoke(_checkRaisedThisRun) ?? "";
                _checkRaisedThisRun = false;
                if (GetSessionEvidence != null)
                    Logger.Log.Info("Translation stopped. " + DescribeSessionEvidence(GetSessionEvidence(), _sessionCheck.Kind)
                                    + (string.IsNullOrEmpty(area) ? "" : " " + area));
            }
            _wasTranslating = translating;

            SessionCheckKind before = _sessionCheck.Kind;
            _sessionCheck = NextSessionCheck(translating);
            if (_sessionCheck.Kind != before && _sessionCheck.Kind != SessionCheckKind.None)
                Logger.Log.Info($"Session check: {_sessionCheck.Kind}. " + DescribeSessionEvidence(GetSessionEvidence?.Invoke() ?? default, _sessionCheck.Kind));
            return _sessionCheck.Kind;
        }

        private void UpdateSessionCheckTicker(bool translating)
        {
            if (translating && _sessionCheckTicker == null)
            {
                _sessionCheckTicker = new DispatcherTimer(DispatcherPriority.Background) { Interval = SessionCheckInterval };
                _sessionCheckTicker.Tick += (_, __) =>
                {
                    bool running = IsOcrRunning?.Invoke() ?? false;
                    if (!running || NextSessionCheck(true).Kind != _sessionCheck.Kind) UpdateDashboardStatus();
                    // Recheck each second because the hint timer can deliver
                    // or abandon the message independently.
                    else if (_cardState != null) NotifySessionCheckOnCard(_cardState.Kind);
                };
                _sessionCheckTicker.Start();
            }
            else if (!translating && _sessionCheckTicker != null)
            {
                _sessionCheckTicker.Stop();
                _sessionCheckTicker = null;
            }
        }

        // Reset evidence on restart or area change because the previous frames no longer apply.
        internal void ResetSessionCheck()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(ResetSessionCheck));
                return;
            }
            bool shown = _sessionCheck.Kind != SessionCheckKind.None;
            _sessionCheck = default;
            if (shown) UpdateDashboardStatus();
        }

        private void DismissSessionCheck()
        {
            if (_sessionCheck.Kind == SessionCheckKind.None) return;
            Logger.Log.Info($"Session check: the player acted on {_sessionCheck.Kind}.");
            _sessionCheck = _sessionCheck.Dismiss();
            _checkBalloonsMuted = true;
        }

        private void OpenDialogueAreaFromCheck()
        {
            DismissSessionCheck();
            SelectTabByTag("Regions");
            UpdateDashboardStatus();
        }

        // Give the in-game hint priority.
        // A higher priority failure on Start must also suppress the balloon.
        private void NotifySessionCheckOnCard(StartCardKind shown)
        {
            SessionCheckKind kind = StartCardModel.SessionCheckOf(shown);
            long nowMs = Environment.TickCount64;
            _checkWait = NextCheckWait(_checkWait, kind, IsActive, nowMs);
            if (kind != SessionCheckKind.None) _checkRaisedThisRun = true;
            int bit = BalloonBit(shown);
            // Silencing warnings must not suppress the first successful line.
            if (bit == 0 || (kind != SessionCheckKind.None && _checkBalloonsMuted)) return;
            if ((_checkBalloonsShown & bit) != 0) return;
            // Count waiting time only while the player is outside this window.
            HintCheckAnswer inGame = _checkWait is { } wait
                ? AskHintCard?.Invoke(kind, (nowMs - wait.SinceMs) / 1000.0) ?? HintCheckAnswer.Cannot
                : HintCheckAnswer.Cannot;
            switch (BalloonDecision(IsActive, StartPageInView(), inGame))
            {
                case CheckBalloon.SeenOnCard:
                case CheckBalloon.SaidInGame:
                    _checkBalloonsShown |= bit;   // the player has read it, here or in the game: no balloon, now or later
                    break;
                case CheckBalloon.Send:
                    _checkBalloonsShown |= bit;
                    var (title, body) = shown == StartCardKind.FirstLineWorks
                        ? (L("shell_Card_FirstLine", "It works: subtitles are showing"),
                           L("shell_Card_FirstLine_Detail", "That was your first translated line. From now on Kaption puts subtitles on screen whenever someone in the game speaks."))
                        : SessionCheckText(kind, L, Services.Detection.DialogueAreaStore.Mode == Services.Detection.DialogueAreaMode.Auto);
                    notifyIcon?.ShowBalloonTip(title, body, onClick: ShowStartPage);
                    break;
            }
        }

        internal enum CheckBalloon { Send, SeenOnCard, Wait, SaidInGame }

        internal readonly record struct CheckWait(SessionCheckKind Kind, long SinceMs);

        // Even a brief visit resets the wait
        // so a balloon cannot appear just as hints resume in the game.
        internal static CheckWait? NextCheckWait(CheckWait? current, SessionCheckKind kind, bool windowActive, long nowMs) =>
            windowActive || kind == SessionCheckKind.None ? null
            : current is { } wait && wait.Kind == kind ? wait
            : new CheckWait(kind, nowMs);

        internal static int BalloonBit(StartCardKind shown) =>
            shown == StartCardKind.FirstLineWorks ? 1 << 30
            : StartCardModel.SessionCheckOf(shown) is var kind && kind != SessionCheckKind.None ? 1 << (int)kind : 0;

        // Visiting Start counts as seeing the message.
        // Other pages pause delivery until the player returns to Start or the game.
        internal static CheckBalloon BalloonDecision(bool windowActive, bool startPageInView, HintCheckAnswer inGame) =>
            windowActive ? (startPageInView ? CheckBalloon.SeenOnCard : CheckBalloon.Wait)
            : inGame switch
            {
                HintCheckAnswer.Shown => CheckBalloon.SaidInGame,
                HintCheckAnswer.Later => CheckBalloon.Wait,
                _ => CheckBalloon.Send,
            };

        /// <summary>A hidden window does no visual work. Tests that never open it say yes here.</summary>
        internal Func<bool> CountsAsShown;

        private bool InView => CountsAsShown?.Invoke() ?? (IsVisible && WindowState != System.Windows.WindowState.Minimized);

        private bool StartPageInView() =>
            InView && (NavTabs?.SelectedItem as System.Windows.Controls.TabItem)?.Tag as string == SettingsNavigation.Home;

        private void InitializeSessionCheck()
        {
            void Reconsider()
            {
                if (_cardState != null) NotifySessionCheckOnCard(_cardState.Kind);
            }
            Activated += (_, __) => Reconsider();
            Deactivated += (_, __) => Reconsider();
            NavTabs.SelectionChanged += (s, e) =>
            {
                if (ReferenceEquals(e.OriginalSource, NavTabs)) Reconsider();
            };
        }

        internal static (string Title, string Body) SessionCheckText(SessionCheckKind kind, Func<string, string, string> L, bool areaAutomatic = false) => kind switch
        {
            SessionCheckKind.FullScreen => (L("shell_Card_FullScreen", "Kaption can't see the game"),
                areaAutomatic
                    ? L("shell_Card_FullScreen_Detail_Auto", "The picture from the game is black. That usually means exclusive full screen: switch the game to Borderless or Windowed.")
                    : L("shell_Card_FullScreen_Detail", "The picture from the dialogue frame is black. That usually means the game runs in full screen: switch it to Borderless or Windowed. If it already is, check where the dialogue frame sits.")),
            SessionCheckKind.NoMatch => (L("shell_Card_NoMatch", "Kaption sees text but can't find the line"),
                areaAutomatic
                    ? L("shell_Card_NoMatch_Detail_Auto", "Is the game's text set to English? Kaption translates from English.")
                    : L("shell_Card_NoMatch_Detail", "Is the game's text set to English? Kaption translates from the English text. If it is, check that the dialogue frame covers the whole dialogue box.")),
            SessionCheckKind.NoDialogue => (L("shell_Card_NoDialogue", "No dialogue seen yet"),
                areaAutomatic
                    ? L("shell_Card_NoDialogue_Detail_Auto", "Talk to someone in the game and the Polish line shows up by itself.")
                    : L("shell_Card_NoDialogue_Detail", "Talk to someone in the game and the Polish line shows up. If a dialogue is on screen right now and nothing appears, check where the dialogue frame sits.")),
            _ => (string.Empty, string.Empty),
        };

        // Record the first line immediately so it counts only once per install.
        // Keep it visible until translation stops.
        private bool ConfirmFirstLine()
        {
            if (_firstLineShown || !Config.Get(FirstLinePendingKey, false)) return false;
            Config.Set(FirstLinePendingKey, false);
            _firstLineShown = true;
            Logger.Log.Info("First translated line on this install: the Start card says it works.");
            return true;
        }

        internal static string DescribeSessionEvidence(SessionEvidenceSnapshot e, SessionCheckKind check) =>
            string.Format(CultureInfo.InvariantCulture,
                "Session reads: {0} dialogue-shaped, {1} matched, {2} pack hits outside dialogue, {3} black frames; {4} unmatched in a row; game in front {5:0} s{6}; check: {7}",
                e.DialogueReads, e.MatchedReads, e.PackHits, e.BlackFrames, e.UnmatchedRun, e.InFrontSeconds,
                e.SawPicture ? string.Empty : ", no picture seen", check);
    }
}
