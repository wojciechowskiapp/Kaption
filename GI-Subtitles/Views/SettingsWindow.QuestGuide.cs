using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Today;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views;

/// <summary>
/// Start › the guide for the quest the player is in. The dialogue graph is asked only while Start is on screen, never by
/// the subtitle path, and only the player's click opens the page. No sure quest or no guide: no card.
/// </summary>
public partial class SettingsWindow
{
    // For Start left open on a second screen: a new quest shows, an old one goes.
    private static readonly TimeSpan QuestLookEvery = TimeSpan.FromSeconds(10);
    private DispatcherTimer _questClock;
    private bool _lookingForGuide;
    private string _questGuideUrl;

    private void InitializeQuestGuide()
    {
        if (QuestGuideCard == null) return;
        _questClock = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = QuestLookEvery };
        _questClock.Tick += (_, _) => _ = RefreshQuestGuideAsync();
        StartLayout.IsVisibleChanged += (_, _) => FollowQuest();
        StateChanged += (_, _) => FollowQuest();
        UiLanguage.Changed += OnQuestGuideLanguageChanged;
        Closed += (_, _) =>
        {
            _questClock.Stop();
            UiLanguage.Changed -= OnQuestGuideLanguageChanged;
        };
    }

    private void OnQuestGuideLanguageChanged(object sender, EventArgs e) => FollowQuest();

    private void FollowQuest()
    {
        _questClock.Stop();
        if (!StartLayout.IsVisible || WindowState == WindowState.Minimized) return;
        _questClock.Start();
        _ = RefreshQuestGuideAsync();
    }

    internal async Task RefreshQuestGuideAsync()
    {
        if (_lookingForGuide) return; // the list is on its way; the clock looks again
        _lookingForGuide = true;
        try
        {
            DateTime now = DateTime.UtcNow;
            string quest = ContextEngine?.GetPlayedQuestTitle(now);
            QuestGuide guide = quest == null ? null : await QuestGuideList.FindAsync(TodayCardSettings.ActiveGame(), quest, now);
            ShowQuestGuide(quest, guide);
        }
        catch (Exception ex)
        {
            Logger.Log.Warn($"Quest guide on Start not shown: {ex.GetType().Name}");
            ShowQuestGuide(null, null);
        }
        finally { _lookingForGuide = false; }
    }

    private void ShowQuestGuide(string quest, QuestGuide guide)
    {
        bool polish = CharacterPageLink.IsPolish(UiLanguage.Current);
        // The source name is counted by the site (landing/src/lib/umami.mjs, CAMPAIGN).
        _questGuideUrl = guide == null ? null : guide.Url(polish) + "?utm_source=start-guide";
        QuestGuideCard.Visibility = guide == null ? Visibility.Collapsed : Visibility.Visible;
        if (guide == null) return;
        QuestGuideName.Text = quest;
        QuestGuideHint.Text = L("QuestGuide_Hint", "Guide for this quest") + (polish && guide.Pl == null ? " (EN)" : "");
        AutomationProperties.SetName(QuestGuideCard, QuestGuideHint.Text + ": " + quest);
    }

    private void QuestGuide_Click(object sender, RoutedEventArgs e)
    {
        if (_questGuideUrl == null) return;
        OpenUrl(_questGuideUrl);
        Count(Services.Usage.UsageItems.LinkQuests);
    }
}
