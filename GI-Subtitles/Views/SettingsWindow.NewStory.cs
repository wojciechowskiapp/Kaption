using System;
using System.Windows;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Notices;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    public partial class SettingsWindow
    {
        private NewStoryNotice _newStory;
        private bool _syncingNewStoryToggle;

        private void InitializeNewStory()
        {
            SyncNewStoryToggle();
            NewStoryNotices.Default.Changed += OnNewStoryChanged;
            Closed += (_, __) => NewStoryNotices.Default.Changed -= OnNewStoryChanged;
            RefreshNewStoryLine();
        }

        // Use BeginInvoke for sync notifications
        // because the dispatcher may already be shutting down.
        private void OnNewStoryChanged()
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(RefreshNewStoryLine));
        }

        private void SyncNewStoryToggle()
        {
            if (NewStoryToggle == null) return;
            _syncingNewStoryToggle = true;
            try { NewStoryToggle.IsChecked = NewStoryNotices.Default.Enabled; }
            finally { _syncingNewStoryToggle = false; }
        }

        private void NewStoryToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsInitialized || _syncingNewStoryToggle) return;
            bool on = NewStoryToggle.IsChecked == true;
            Config.Set(NewStoryNotices.EnabledKey, on);
            Logger.Log.Info($"New story notices turned {(on ? "on" : "off")}.");
            NewStoryNotices.Default.OnEnabledChanged();
        }

        private void RefreshNewStoryLine()
        {
            if (NewStoryCard == null) return;
            _newStory = NewStoryNotices.Default.Current(DateTimeOffset.UtcNow);
            ApplyNewStoryLineTo(FindName, _newStory, L);
            ApplyNewStoryOverWhatsNew();
        }

        internal static void ApplyNewStoryLineTo(Func<string, object> find, NewStoryNotice notice, Func<string, string, string> L)
        {
            if (!(find("NewStoryCard") is UIElement card)) return;
            if (notice == null)
            {
                card.Visibility = Visibility.Collapsed;
                return;
            }
            if (find("NewStoryLine") is System.Windows.Controls.TextBlock line)
                line.Text = NewStoryText.Line(notice.PartMissing
                        ? L("NewStory_Line_Part_Format", "{0} {1}: part of the new story is still in English, Polish will follow")
                        : L("NewStory_Line_Format", "{0} {1}: the new story is in Polish now"),
                    GameRegionProfile.DisplayNameOf(notice.Game), notice.Version);
            card.Visibility = Visibility.Visible;
        }

        // Hide duplicate news while the story notice is visible.
        // Acknowledging either surface marks the article seen.
        private void ApplyNewStoryOverWhatsNew()
        {
            if (WhatsNewCard == null || _whatsNew == null) return;
            switch (WhatsNewUnderNewStory(
                        acknowledged: NewStoryNotices.Default.Acknowledges(_whatsNew.Game, _whatsNew.GameVersion, _whatsNew.Kind),
                        covered: NewStoryText.CoversReleaseNote(_newStory, _whatsNew.Game, _whatsNew.GameVersion, _whatsNew.Kind),
                        seen: string.Equals(Config.Get<string>(WhatsNewSeenKey, null), _whatsNew.ReleaseId, StringComparison.Ordinal)))
            {
                case WhatsNewFate.MarkSeen:
                    Config.Set(WhatsNewSeenKey, _whatsNew.ReleaseId);
                    WhatsNewCard.Visibility = Visibility.Collapsed;
                    break;
                case WhatsNewFate.Hide:
                    WhatsNewCard.Visibility = Visibility.Collapsed;
                    break;
                case WhatsNewFate.Show:
                    WhatsNewCard.Visibility = Visibility.Visible;
                    break;
            }
        }

        internal enum WhatsNewFate { Leave, Show, Hide, MarkSeen }

        // Disabling the notice without acknowledging it makes the article eligible again.
        internal static WhatsNewFate WhatsNewUnderNewStory(bool acknowledged, bool covered, bool seen) =>
            seen ? WhatsNewFate.Leave
            : acknowledged ? WhatsNewFate.MarkSeen
            : covered ? WhatsNewFate.Hide
            : WhatsNewFate.Show;

        // Keep the notice available for another attempt if the browser fails to open.
        private void NewStoryOpen_Click(object sender, RoutedEventArgs e)
        {
            if (_newStory != null) MainWindow.OpenNewStoryPage(_newStory);
        }

        private void NewStoryDismiss_Click(object sender, RoutedEventArgs e)
        {
            if (_newStory != null) NewStoryNotices.Default.Dismiss(_newStory);
        }
    }
}
