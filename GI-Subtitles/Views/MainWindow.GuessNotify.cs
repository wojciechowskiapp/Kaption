using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Guess;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Notices;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Show at most one ranking balloon a day, outside gameplay and translation. The Start strip does not replace it.
    // Ranking checks must never end the sign-in session.
    public partial class MainWindow
    {
        private GuessStandingPoller _guessPoller;
        private DispatcherTimer _guessGateTicker;
        private readonly GuessNoticeDelivery _guessDelivery = new();
        private GuessDeliveryStep? _guessLoggedStep;

        private void InitGuessNotify()
        {
            var api = new KaptionApiClient();
            _guessPoller = new GuessStandingPoller(ct => FetchGuessStandingAsync(api, ct), HasGuessSession, GuessNotifySettings.Schedule);
            _guessPoller.StandingRead += standing =>
            {
                if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(() => OnGuessStanding(standing)));
            };
            _guessGateTicker = new DispatcherTimer(DispatcherPriority.Background) { Interval = _guessPoller.Schedule.GateRetry };
            _guessGateTicker.Tick += (_, __) => TryDeliverGuessNotice();
            GuessNotifySettings.EnabledChanged += OnGuessNotifyEnabledChanged;
            if (data != null) data.GuessLobbyOpened = OnGuessLobbyOpened;
            if (GuessNotifySettings.Enabled) _guessPoller.Start();
            Closed += (_, __) =>
            {
                GuessNotifySettings.EnabledChanged -= OnGuessNotifyEnabledChanged;
                _guessGateTicker?.Stop();
                _guessPoller?.Dispose();
            };
        }

        private static string CurrentGuessBoard() => GameRegistry.Current.Find(Config.Get("Game", "Genshin"))?.Id;

        private static bool HasGuessSession() =>
            GuessNotifySettings.StandingUrlOverride != null
            || !string.IsNullOrEmpty(App.LicenseService?.CurrentActivation?.DeviceSessionJwt);

        // Send each board's saved server time in since so passes
        // while Kaption was closed still count.
        private static Task<GuessStanding> FetchGuessStandingAsync(KaptionApiClient api, CancellationToken ct)
        {
            string board = CurrentGuessBoard();
            return api.GetGuessStandingAsync(App.LicenseService?.CurrentActivation?.DeviceSessionJwt, board, ct,
                GuessNotifySettings.StandingUrlOverride, GuessOvertakeRule.Since(GuessNotifySettings.Baselines, board));
        }

        private void OnGuessNotifyEnabledChanged()
        {
            if (!Dispatcher.CheckAccess())
            {
                if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(OnGuessNotifyEnabledChanged));
                return;
            }
            if (GuessNotifySettings.Enabled)
            {
                if (_guessPoller?.IsRunning == false) _guessPoller.Start();
                return;
            }
            _guessPoller?.Stop();
            ClearGuessNotice();
        }

        private void OnGuessStanding(GuessStanding standing)
        {
            if (standing == null || !GuessNotifySettings.Enabled) return;
            GuessNotifySettings.Baselines = _guessDelivery.Read(GuessNotifySettings.Baselines, standing, CurrentGuessBoard(),
                GuessNotifySettings.Today(DateTime.Now), GuessNotifySettings.LastShownDay, c => GuessNoticeText.Build(c, GuessL), out var candidate);
            Logger.Log.Info(GuessOvertakeRule.Describe(standing, _guessDelivery.LastOutcome, _guessPoller.DelayAfter(standing)));
            if (candidate != null) _guessLoggedStep = null;
            // A read without a drop replaces what the strip said.
            data?.ShowGuessRankNotice(_guessDelivery.Notice);
            TryDeliverGuessNotice();
        }

        private void TryDeliverGuessNotice()
        {
            if (_guessDelivery.Notice == null || !_guessDelivery.Undelivered)
            {
                // Remove superseded notices from the shared queue too.
                NoticeGate.Default.Withdraw(NoticeKind.GuessRank);
                _guessGateTicker?.Stop();
                return;
            }
            string today = GuessNotifySettings.Today(DateTime.Now);
            // Only eligible notices may reserve a place in NoticeGate.
            DateTimeOffset now = DateTimeOffset.Now;
            var decision = _guessDelivery.Next(today, GuessNotifySettings.Enabled, NoticeGateResult.Show);
            if (decision.Step == GuessDeliveryStep.ShowBalloon)
            {
                bool shownToday = string.Equals(GuessNotifySettings.LastShownDay, today, StringComparison.Ordinal);
                decision = _guessDelivery.Next(today, true, NoticeGate.Default.Ask(NoticeKind.GuessRank, true, shownToday, now,
                    () => NoticeScreen.Read(OCRTimer.IsEnabled)));
            }
            else
            {
                NoticeGate.Default.Withdraw(NoticeKind.GuessRank);
            }
            switch (decision.Step)
            {
                case GuessDeliveryStep.ShowBalloon:
                    var notice = _guessDelivery.Notice;
                    notify?.ShowBalloonTip(notice.Title, notice.Body, onClick: OpenGuessLobbyFromNotice);
                    NoticeGate.Default.Shown(NoticeKind.GuessRank, now);
                    MarkGuessDelivered(today);
                    break;
                case GuessDeliveryStep.Disabled:
                    LogGuessDecision(decision.Step, "Guess ranking notice dropped: notices are turned off.");
                    ClearGuessNotice();
                    break;
                case GuessDeliveryStep.Expired:
                    LogGuessDecision(decision.Step, $"Guess ranking notice from {_guessDelivery.PendingDay} not shown as a tray notice today; "
                                                    + "the Start strip keeps it and the next read finds the drop again.");
                    _guessGateTicker?.Stop();
                    break;
                case GuessDeliveryStep.CappedToday:
                    LogGuessDecision(decision.Step, $"Guess ranking notice waits for tomorrow: one already reached you today ({GuessNotifySettings.LastShownDay}); "
                                                    + "the Start strip shows it.");
                    _guessGateTicker?.Stop();
                    break;
                case GuessDeliveryStep.Idle:
                    _guessGateTicker?.Stop();
                    break;
                default:
                    if (_guessGateTicker?.IsEnabled == false)
                    {
                        _guessGateTicker.Interval = _guessPoller.Schedule.GateRetry;
                        Logger.Log.Info($"Guess ranking notice waits ({decision.Gate}); the Start strip shows it meanwhile; checking again every {_guessGateTicker.Interval}.");
                        _guessGateTicker.Start();
                    }
                    break;
            }
        }

        // Log transitions only because polls repeat every 60 seconds.
        private void LogGuessDecision(GuessDeliveryStep step, string line)
        {
            if (_guessLoggedStep == step) return;
            _guessLoggedStep = step;
            Logger.Log.Info(line);
        }

        private void MarkGuessDelivered(string today)
        {
            GuessNotifySettings.LastShownDay = today;
            GuessNotifySettings.Baselines = _guessDelivery.Delivered(GuessNotifySettings.Baselines, CurrentGuessBoard());
            _guessGateTicker?.Stop();
            _guessLoggedStep = null;
            Logger.Log.Info($"Guess ranking notice shown as a tray notice ({_guessDelivery.Notice?.Board}).");
        }

        private void ClearGuessNotice()
        {
            _guessDelivery.Clear();
            NoticeGate.Default.Withdraw(NoticeKind.GuessRank);
            _guessGateTicker?.Stop();
            data?.ShowGuessRankNotice(null);
        }

        // Opening the ranking resets the baseline for the next drop.
        private void OnGuessLobbyOpened()
        {
            GuessNotifySettings.Baselines = _guessDelivery.LobbyOpened(GuessNotifySettings.Baselines, CurrentGuessBoard());
            ClearGuessNotice();
        }

        private void OpenGuessLobbyFromNotice()
        {
            if (TryOpenGuessLobby(Shell.SiteUrl.Open)) OnGuessLobbyOpened();
        }

        internal static bool TryOpenGuessLobby(Action<string> launch)
        {
            string url = GuessLinks.RankedLobby(UiLanguage.Current);
            if (!GuessLinks.IsSitePage(url)) return false;
            try { launch(url); return true; }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Guess ranking: lobby not opened: {ex.GetType().Name}");
                return false;
            }
        }

        private string GuessL(string key, string fallback) => TryFindResource(key) as string ?? fallback;
    }
}
