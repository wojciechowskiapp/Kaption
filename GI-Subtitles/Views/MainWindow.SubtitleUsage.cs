using System;
using System.IO;
using System.Windows.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Chat;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Usage;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views;

public partial class MainWindow
{
    private readonly SubtitleUsage _usage = new(Path.Combine(GameDataPaths.Root, "usage", "v1"));
    private static string CurrentAccount => App.LicenseService?.CurrentActivation?.UserId;

    private void InitSubtitleUsage()
    {
        long retryAt = 0;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(10) };
        InitUsageCounts();
        timer.Tick += (_, _) => { Record(false); CountPlayAndFacts(); };
        timer.Start();
        Closed += (_, _) => { timer.Stop(); Record(true); UsageCounters.Default.Save(); _playerChat?.Close(); };

        void Record(bool closing)
        {
            long now = Environment.TickCount64;
            if (!closing && now < retryAt) return;
            try
            {
                if (closing) { _usage.Flush(); return; }
                bool active = PlayingWithSubtitles() && Config.Get(PlayerChatClient.TrackUsageKey, true);
                string game = active ? GameRegistry.Current.Find(Game)?.Id : null;
                _usage.Tick(CurrentAccount, game, DateTime.Now, now);
            }
            catch (Exception error)
            {
                _usage.BreakInterval();
                retryAt = now + 60_000;
                Logger.Log.Warn($"Local usage unavailable ({error.GetType().Name}).");
            }
        }
    }

    /// <summary>One more line today, under the same switch as the time. Nothing is written here.</summary>
    private void CountUsageLine()
    {
        if (ShowText) CountLineShown();
        if (ShowText && Config.Get(PlayerChatClient.TrackUsageKey, true))
            _usage.Line(CurrentAccount, GameRegistry.Current.Find(Game)?.Id, DateTime.Now);
    }

    private ChatUsage ChatTotals()
    {
        var summary = _usage.Year(CurrentAccount, DateTime.Today.Year);
        return new ChatUsage((int)(summary.Seconds / 60), summary.Days, summary.Year);
    }
}
