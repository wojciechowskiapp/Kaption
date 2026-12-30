using System;
using System.IO;
using System.Windows.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Chat;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Usage;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views;

public partial class MainWindow
{
    private readonly SubtitleUsage _usage = new(Path.Combine(GameDataPaths.Root, "usage", "v1"), AccountDays.Default);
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
                AccountDays.Default.SaveSoon(now, closing);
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

    // Line counts share the playtime switch and never write to disk on this path.
    private void CountUsageLine()
    {
        if (ShowText) CountLineShown();
        if (ShowText && Config.Get(PlayerChatClient.TrackUsageKey, true))
            _usage.Line(CurrentAccount, GameRegistry.Current.Find(Game)?.Id, DateTime.Now,
                AccountDays.Default.Allows(CurrentAccount) ? SpeakingCharacter() : null);
    }

    /// <summary>
    /// The id of the character whose name is on screen, for the lines per character. The name itself is never kept, and
    /// one the player gave themselves is no character's.
    /// </summary>
    private string SpeakingCharacter()
    {
        string name = _detectedNpcName;
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (string.Equals(name.Trim(), Config.Get<string>("PlayerName", "")?.Trim(), StringComparison.OrdinalIgnoreCase)) return null;
        // Read once per game, away from this thread. Until then the lines count without a character.
        if (CharacterCatalogService.StateOf(Game) == CatalogLoadState.NotLoaded) _ = CharacterCatalogService.GetAsync(Game);
        return SpeakerCharacter.Find(Game, name).Character?.Id;
    }

    private void CountQuickTranslation(bool repeat)
    {
        Count(repeat ? UsageItems.QuickTranslateAgain : UsageItems.QuickTranslateNew);
        AccountDays.Default.QuickTranslation(CurrentAccount, GameRegistry.Current.Find(Game)?.Id, DateOnly.FromDateTime(DateTime.Now));
    }

    private ChatUsage ChatTotals()
    {
        var summary = _usage.Year(CurrentAccount, DateTime.Today.Year);
        return new ChatUsage((int)(summary.Seconds / 60), summary.Days, summary.Year);
    }
}
