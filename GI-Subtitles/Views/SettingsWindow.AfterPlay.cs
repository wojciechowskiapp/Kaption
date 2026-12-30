using System;
using System.Windows;
using GI_Subtitles.Services.Notices;
using GI_Subtitles.Services.Usage;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// Start › the question after a good session (<see cref="AfterPlay"/>). Each has a card and buttons of its own: a click
    /// meant for one can never answer the other, which would switch the usage counts on without a yes.
    /// </summary>
    public partial class SettingsWindow
    {
        private void InitializeAfterPlay()
        {
            AfterPlay.Default.Changed += RefreshAfterPlayCards;
            UsageConsent.Default.Changed += RefreshAfterPlayCards;
            Closed += (_, _) =>
            {
                AfterPlay.Default.Changed -= RefreshAfterPlayCards;
                UsageConsent.Default.Changed -= RefreshAfterPlayCards;
            };
            RefreshAfterPlayCards();
        }

        private void RefreshAfterPlayCards() =>
            ShowAfterPlay(FindName, Common.E2EMode.IsActive ? AfterPlayQuestion.None : AfterPlay.Default.Question);

        /// <summary>Shows the question's card, or none (the render tests call this on the loose XAML).</summary>
        internal static void ShowAfterPlay(Func<string, object> find, AfterPlayQuestion question)
        {
            ((UIElement)find("AskNoteCard")).Visibility = question == AfterPlayQuestion.Feedback ? Visibility.Visible : Visibility.Collapsed;
            ((UIElement)find("AskCountsCard")).Visibility = question == AfterPlayQuestion.UsageCounts ? Visibility.Visible : Visibility.Collapsed;
        }

        private void AskNoteWrite_Click(object sender, RoutedEventArgs e) => WriteNoteAfterPlay();

        private void AskNoteNotNow_Click(object sender, RoutedEventArgs e) => AfterPlay.Default.FeedbackAnswered();

        private void AskNoteNever_Click(object sender, RoutedEventArgs e) => AfterPlay.Default.NoMoreFeedbackQuestions();

        private void AskCountsYes_Click(object sender, RoutedEventArgs e) => AnswerCountsAfterPlay(true);

        private void AskCountsNo_Click(object sender, RoutedEventArgs e) => AnswerCountsAfterPlay(false);

        // The full list stands under the switch itself, and the card stays until it is answered.
        private void AskCountsWhat_Click(object sender, RoutedEventArgs e) => SelectTabByTag(SettingsNavigation.SectionPrivacy);

        private void AnswerCountsAfterPlay(bool count)
        {
            try { AfterPlay.Default.AnswerUsageCounts(count); }
            catch (Exception ex) { Logger.Log.Warn($"Usage counts: saving the answer failed: {ex.Message}"); }
            SyncUsageCountsCheckBox();
        }

        /// <summary>From the card and from the tray notice: Kaption's window with the note in front of it.</summary>
        internal void WriteNoteAfterPlay()
        {
            ShowStartPage();
            AfterPlay.Default.FeedbackAnswered();
            DashSendFeedback_Click(this, null);
        }
    }
}
