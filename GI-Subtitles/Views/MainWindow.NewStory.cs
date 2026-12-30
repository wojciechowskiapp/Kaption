using System;
using System.Collections.Generic;
using System.Windows.Threading;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Guess;
using GI_Subtitles.Services.Notices;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Notify once per game version, outside gameplay and translation.
    public partial class MainWindow
    {
        private readonly NewStoryBalloonQueue _newStoryBalloons = new();
        private DispatcherTimer _newStoryRetry;

        private void InitNewStoryNotice()
        {
            _newStoryRetry = new DispatcherTimer(DispatcherPriority.Background) { Interval = GuessNotifySettings.Schedule(null).GateRetry };
            _newStoryRetry.Tick += (_, __) => DeliverNewStoryBalloons();
            NewStoryNotices.Default.Raised += OnNewStoryRaised;
            NewStoryNotices.Default.Changed += OnNewStoryChanged;
            Closed += (_, __) =>
            {
                NewStoryNotices.Default.Raised -= OnNewStoryRaised;
                NewStoryNotices.Default.Changed -= OnNewStoryChanged;
                _newStoryRetry.Stop();
            };
            // The startup sync may have finished before the tray icon existed.
            CollectNewStoryNotices();
        }

        // The sync thread uses BeginInvoke because Invoke can throw during dispatcher shutdown.
        private void OnNewStoryRaised()
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(CollectNewStoryNotices));
        }

        private void OnNewStoryChanged()
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(DropClosedNewStoryNotices));
        }

        private void CollectNewStoryNotices()
        {
            _newStoryBalloons.Add(NewStoryNotices.Default.TakeUndelivered());
            DeliverNewStoryBalloons();
        }

        // Dismissing a story or disabling notices also cancels its pending balloon.
        private void DropClosedNewStoryNotices()
        {
            var now = DateTimeOffset.UtcNow;
            _newStoryBalloons.KeepOnly(n => NewStoryNotices.Default.IsPending(n, now));
            if (_newStoryBalloons.Count == 0)
            {
                _newStoryRetry?.Stop();
                NoticeGate.Default.Withdraw(NoticeKind.StoryReady);
            }
        }

        private void DeliverNewStoryBalloons()
        {
            var now = DateTimeOffset.UtcNow;
            _newStoryBalloons.KeepOnly(n => NewStoryNotices.Default.IsPending(n, now));
            if (_newStoryBalloons.Count == 0)
            {
                _newStoryRetry?.Stop();
                NoticeGate.Default.Withdraw(NoticeKind.StoryReady);
                return;
            }
            // Story notices have priority but share the daily limit.
            // Keep the Start entry while waiting for tomorrow.
            var gate = NoticeGate.Default.Ask(NoticeKind.StoryReady, true, false, now, () => NoticeScreen.Read(OCRTimer.IsEnabled));
            if (gate != NoticeGateResult.Show)
            {
                if (!_newStoryRetry.IsEnabled)
                {
                    Logger.Log.Info($"New story notice waits ({gate}); Start shows the line meanwhile.");
                    _newStoryRetry.Start();
                }
                return;
            }
            // Windows shows one balloon at a time. Leave the next game for another tick.
            var notice = _newStoryBalloons.TakeNext();
            string game = GameRegionProfile.DisplayNameOf(notice.Game);
            string title = NewStoryText.Line(LocalizedString("NewStory_Balloon_Title_Format", "{0} {1}"), game, notice.Version);
            string body = notice.PartMissing
                ? LocalizedString("NewStory_Balloon_Body_Part", "Part of the new story is still in English. We'll let you know when the rest is in Polish.")
                : LocalizedString("NewStory_Balloon_Body", "The new story is in Polish now. Click to see what's in it.");
            notify?.ShowBalloonTip(title, body, onClick: () => OpenNewStoryPage(notice));
            NoticeGate.Default.Shown(NoticeKind.StoryReady, now);
            Logger.Log.Info($"New story notice shown as a tray notice: {notice.Id}.");
            if (_newStoryBalloons.Count > 0) _newStoryRetry.Start();
            else _newStoryRetry.Stop();
        }

        // Dismiss only after the link opens so players can retry failed launches.
        internal static bool OpenNewStoryPage(NewStoryNotice notice)
        {
            string url = NewStoryText.PageUrl(LocalizedString("shell_Url_ReleaseNote_Format", "https://kaption.one/pl/aktualizacje/{0}/"), notice);
            if (!TryOpenNewStoryPage(url, Shell.SiteUrl.Open)) return false;
            NewStoryNotices.Default.Dismiss(notice);
            return true;
        }

        internal static bool TryOpenNewStoryPage(string url, Action<string> launch)
        {
            if (string.IsNullOrEmpty(url)) return false;
            try
            {
                launch(url);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"New story notice: page not opened: {ex.GetType().Name}");
                return false;
            }
        }
    }
}
