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

// Query the graph only while Start is visible, outside the subtitle loop.
// Require a confident match and a click to open a guide.
public partial class SettingsWindow
{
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
        if (_lookingForGuide) return;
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
        // The site counts this campaign source.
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
