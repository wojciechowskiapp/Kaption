using System;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Services.Usage;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    /// <summary>"Send usage counts" in Help › Privacy, and what this window counts for it (Services/Usage/UsageCounters.cs).</summary>
    public partial class SettingsWindow
    {
        private bool _syncingUsageCounts;

        private static void Count(UsageItem item) => UsageCounters.Default.Add(item);

        private void InitializeUsageCounts()
        {
            SyncUsageCountsCheckBox();
            Activated += (_, _) => SyncUsageCountsCheckBox(); // setup run again may have changed the answer
            NavTabs.SelectionChanged += (_, e) =>
            {
                if (!ReferenceEquals(e.OriginalSource, NavTabs)) return;
                switch ((NavTabs.SelectedItem as TabItem)?.Tag as string)
                {
                    case SettingsNavigation.Characters:
                        Count(UsageItems.CharactersOpen);
                        break;
                    case SettingsNavigation.Game or SettingsNavigation.Look or SettingsNavigation.Hotkeys:
                        Count(UsageItems.SettingsOpen);
                        break;
                }
            };
        }

        /// <summary>Shows the stored answer without answering anything (the privacy question and setup change it too).</summary>
        private void SyncUsageCountsCheckBox()
        {
            _syncingUsageCounts = true;
            try { UsageCountsCheckBox.IsChecked = UsageConsent.Default.Enabled; }
            finally { _syncingUsageCounts = false; }
        }

        private void UsageCountsCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (_syncingUsageCounts) return;
            try { UsageConsent.Default.Answer(UsageCountsCheckBox.IsChecked == true, "Help › Privacy"); }
            catch (Exception ex) { Logger.Log.Warn($"Usage counts: saving the answer failed: {ex.Message}"); }
        }
    }
}
