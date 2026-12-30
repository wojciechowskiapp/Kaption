using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Notices;
using GI_Subtitles.Services.Notices.WhatsNew;
using GI_Subtitles.Services.Stamina;
using GI_Subtitles.Services.Today;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Show at most one startup notice.
    // Update news takes priority over the daily reminder, even on a tray launch.
    public partial class MainWindow
    {
        // Check at least hourly to catch clock changes and wake from sleep.
        private static readonly TimeSpan StartNoticeMaxSleep = TimeSpan.FromHours(1);
        // Retry later when the site is unavailable and today's data may still arrive.
        private static readonly TimeSpan StartNoticeNoContentRetry = TimeSpan.FromMinutes(30);

        private DispatcherTimer _startNoticeTimer;
        private bool _startNoticeBusy, _startNoticePicked, _startWindowShown, _startNewsTrayOwed;
        private string _startSpentOn;
        private NoticeGateResult? _startLoggedGate;
        private string _startLoggedNothingOn;

        // End-to-end sessions suppress timed notices unless explicitly enabled.
        public const string InE2EKey = "StartNotices.InE2E";

        private void InitStartupNotices(bool windowShown)
        {
            if (Common.E2EMode.IsActive && !Config.Get(InE2EKey, false))
            {
                Logger.Log.Info($"Start notice: none in the end-to-end mode ({InE2EKey} lets them out).");
                return;
            }
            _startWindowShown = windowShown;
            _startNoticeTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = DayNoticeSettings.Delay };
            _startNoticeTimer.Tick += (_, __) => StartNoticeTick();
            _startNoticeTimer.Start();
            DayNoticeSettings.Changed += OnDayNoticeSettingsChanged;
            Closed += (_, __) =>
            {
                DayNoticeSettings.Changed -= OnDayNoticeSettingsChanged;
                _startNoticeTimer.Stop();
            };
        }

        private void OnDayNoticeSettingsChanged()
        {
            if (Dispatcher.HasShutdownStarted) return;
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(OnDayNoticeSettingsChanged));
                return;
            }
            if (_startNoticeTimer == null || _startNoticeBusy || !_startNoticePicked) return;
            _startNoticeTimer.Stop();
            _startNoticeTimer.Interval = DayNoticeSettings.Delay;
            _startNoticeTimer.Start();
        }

        private async void StartNoticeTick()
        {
            _startNoticeTimer.Stop();
            if (_startNoticeBusy || Dispatcher.HasShutdownStarted) return;
            _startNoticeBusy = true;
            TimeSpan next = StartNoticeMaxSleep;
            try
            {
                next = await StartNoticeStepAsync();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Start notice: a look failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _startNoticeBusy = false;
            }
            if (Dispatcher.HasShutdownStarted) return;
            _startNoticeTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(next.TotalSeconds, 1, StartNoticeMaxSleep.TotalSeconds));
            _startNoticeTimer.Start();
        }

        private async Task<TimeSpan> StartNoticeStepAsync()
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            // Everything the day's notice depends on,
            // read once: the waits below can outlast any of it.
            DayNoticeRequest request = CaptureDayNotice(now);
            string dayKey = request.DayKey;
            TimeSpan untilNextDay = request.DayEnds - now + DayNoticeSettings.Delay;

            if (!_startNoticePicked)
            {
                _startNoticePicked = true;
                // A dismissed card still counts as this launch's notice.
                Version level = data?.WhatsNewLevel;
                bool led = data?.WhatsNewLedThisStart == true;
                StartNoticeKind kind = StartNoticePlanner.Pick(newsWaiting: led || level != null, windowShown: _startWindowShown && led,
                    trayToldNews: level != null && ConfigWhatsNewMemory.Default.TrayTold == level);
                if (kind == StartNoticeKind.NewsCard)
                {
                    _startSpentOn = dayKey;
                    Logger.Log.Info("Start notice: the news card led Start; the notice of the day waits for the next start.");
                }
                _startNewsTrayOwed = kind == StartNoticeKind.NewsTray;
            }

            if (_startNewsTrayOwed)
            {
                Version level = data?.WhatsNewLevel;
                IReadOnlyList<string> titles = data?.WhatsNewTitles ?? Array.Empty<string>();
                StartNoticePlanner.NewsTrayStep news = StartNoticePlanner.NewsTray(data?.WhatsNewPresentedThisRun == true, level == null ? 0 : titles.Count);
                if (news != StartNoticePlanner.NewsTrayStep.Send)
                {
                    _startNewsTrayOwed = false;
                    NoticeGate.Default.Withdraw(NoticeKind.KaptionNews);
                    if (news == StartNoticePlanner.NewsTrayStep.CardSaidIt)
                    {
                        // If the player opened the card while waiting,
                        // spare the shared tray slot.
                        _startSpentOn = dayKey;
                        Logger.Log.Info("Start notice: the news card was opened before the tray could say it; no tray line.");
                    }
                }
                else
                {
                    NoticeGateResult gate = AskStartGate(NoticeKind.KaptionNews, "the news line", now);
                    if (gate == NoticeGateResult.CapReached) return StartNoticeMaxSleep; // the card on Start still says it
                    if (gate != NoticeGateResult.Show) return DayNoticeSettings.Retry;
                    CultureInfo culture = DayNoticeContent.CultureFor(UiLanguage.Current);
                    string body = titles.Count == 1
                        ? string.Format(culture, StartL("WhatsNew_Tray_Body_One", "New: {0}. Click to see."), titles[0])
                        : string.Format(culture, StartL("WhatsNew_Tray_Body_More", "New: {0}, and {1} more. Click to see."), titles[0], titles.Count - 1);
                    if (notify?.ShowBalloonTip(StartL("WhatsNew_Tray_Title", "Kaption has been updated"), body, onClick: () => data?.ShowStartPage()) != true)
                        return DayNoticeSettings.Retry;
                    NoticeGate.Default.Shown(NoticeKind.KaptionNews, now);
                    ConfigWhatsNewMemory.Default.TrayTold = level;
                    _startNewsTrayOwed = false;
                    _startSpentOn = dayKey;
                    Logger.Log.Info($"Start notice: the tray said Kaption {level} has news ({titles.Count}).");
                    return untilNextDay;
                }
            }

            // Check eligibility before reserving a place among other notices.
            DayNoticeStep step = DayNoticeRule.Next(DayNoticeSettings.Enabled, DayNoticeSettings.LastDay, dayKey, _startSpentOn,
                otherWaits: false, mayInterrupt: true);
            if (step != DayNoticeStep.Show)
            {
                NoticeGate.Default.Withdraw(NoticeKind.Today);
                return untilNextDay;
            }
            NoticeGateResult before = AskStartGate(NoticeKind.Today, "the notice of the day", now);
            if (before == NoticeGateResult.CapReached) return StartNoticeMaxSleep;
            if (before != NoticeGateResult.Show) return DayNoticeSettings.Retry;

            // After the last await, recheck game, server,
            // UID and day and send without yielding.
            DayNoticeOutcome outcome = await DayNoticeLoader.PrepareAndDeliverAsync(request,
                r => DayNoticeLoader.BuildAsync(r, TodayCardSources.Live, TodayCardSettings.HasCard, StartL),
                DayNoticeStillCurrent, DeliverDayNotice);
            switch (outcome)
            {
                case DayNoticeOutcome.Delivered:
                    return untilNextDay;
                case DayNoticeOutcome.Stale:
                    Logger.Log.Info("Notice of the day: the game, the server, the UID or the day changed, or a Today card came up, while it was being built; not sent, building it again.");
                    NoticeGate.Default.Withdraw(NoticeKind.Today);
                    return DayNoticeSettings.Delay;
                case DayNoticeOutcome.Nothing:
                    NoticeGate.Default.Withdraw(NoticeKind.Today);
                    if (!string.Equals(_startLoggedNothingOn, dayKey, StringComparison.Ordinal))
                    {
                        _startLoggedNothingOn = dayKey;
                        Logger.Log.Info($"Notice of the day: nothing to say yet for {dayKey}; looking again every {StartNoticeNoContentRetry}.");
                    }
                    return StartNoticeNoContentRetry < untilNextDay ? StartNoticeNoContentRetry : untilNextDay;
                default:
                    return DayNoticeSettings.Retry;
            }
        }

        private static DayNoticeRequest CaptureDayNotice(DateTimeOffset now) =>
            DayNoticeRequest.Capture(GameRegistry.Current.Listed, TodayCardSettings.ActiveGame(), TodayCardSettings.ServerId,
                FarmCardSettings.Uid, LastPlayedWithKaption, TodayCardSettings.LastShownDay, UiLanguage.Current, now);

        private static bool DayNoticeStillCurrent(DayNoticeRequest request) =>
            DayNoticeSettings.Enabled
            && request.StillCurrent(TodayCardSettings.ActiveGame(), TodayCardSettings.ServerId, FarmCardSettings.Uid,
                TodayCardSettings.LastShownDay, DateTimeOffset.UtcNow);

        // Gameplay can resume while loading.
        // Check the gate again and record the day only after delivery.
        private bool DeliverDayNotice(DayNoticeRequest request, DayNoticeText text)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (AskStartGate(NoticeKind.Today, "the notice of the day", now) != NoticeGateResult.Show) return false;
            bool opensCard = text.OpensCard;
            string game = request.Selected?.Id;
            string dayKey = request.DayKey;
            if (notify?.ShowBalloonTip(text.Title, text.Body, onClick: () => OpenDayNotice(opensCard, game)) != true)
            {
                // No tray icon to say it with: the day is not spent, the next look tries again.
                Logger.Log.Info("Notice of the day: the tray could not show it; trying again.");
                return false;
            }
            NoticeGate.Default.Shown(NoticeKind.Today, now);
            DayNoticeSettings.LastDay = dayKey;
            _startSpentOn = dayKey;
            Logger.Log.Info($"Notice of the day shown as a tray notice for {dayKey}: \"{text.Title}\".");
            return true;
        }

        private NoticeGateResult AskStartGate(NoticeKind kind, string what, DateTimeOffset now)
        {
            NoticeGateResult gate = NoticeGate.Default.Ask(kind, kindEnabled: true, kindShownToday: false, now,
                () => NoticeScreen.Read(OCRTimer.IsEnabled));
            if (gate == NoticeGateResult.Show)
            {
                _startLoggedGate = null;
                return gate;
            }
            if (_startLoggedGate != gate)
            {
                _startLoggedGate = gate;
                Logger.Log.Info(gate == NoticeGateResult.CapReached
                    ? $"Start notice: {what} is not sent today: the day's notices are used up; Start shows it."
                    : $"Start notice: {what} waits ({gate}); checking again every {DayNoticeSettings.Retry}.");
            }
            return gate;
        }

        // A past stamina read still indicates play after opt-out. Suppress the pool details.
        internal static DateTimeOffset? LastPlayedWithKaption(string wireId) =>
            StaminaSettings.LoadSeen(wireId) ?? StaminaSettings.LoadReading(wireId)?.At;

        // A delayed click opens Start if the selected game changed
        // or the notice offered no card.
        private void OpenDayNotice(bool opensCard, string noticeGame)
        {
            GameManifest selected = TodayCardSettings.ActiveGame();
            if (!DayNoticeContent.ClickOpensCard(opensCard, noticeGame, selected?.Id))
            {
                data?.ShowStartPage();
                return;
            }
            // Use the current server's game day to prevent a second automatic showing.
            TodayCardSettings.SetLastShownDay(selected, TodayCardSettings.DayKey(selected, DateTimeOffset.UtcNow, TodayCardSettings.ServerId));
            ShowFarmCardOnDemand();
        }

        private string StartL(string key, string fallback) => TryFindResource(key) as string ?? fallback;
    }
}
