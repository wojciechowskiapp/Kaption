using System;
using System.Windows.Controls;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Views
{
    public partial class SettingsWindow
    {
        private void InitializeExperimentsCard()
        {
            if (ExperimentsCard == null) return;
            ExperimentsCard.Refresh();
            NavTabs.SelectionChanged += OnExperimentsTabChanged;
            UiLanguage.Changed += OnExperimentsLanguageChanged;
            Closed += (_, __) =>
            {
                NavTabs.SelectionChanged -= OnExperimentsTabChanged;
                UiLanguage.Changed -= OnExperimentsLanguageChanged;
            };
        }

        private void OnExperimentsTabChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ReferenceEquals(e.OriginalSource, NavTabs) && (NavTabs.SelectedItem as TabItem)?.Tag as string == SettingsNavigation.Help)
                ExperimentsCard.Refresh();
        }

        private void OnExperimentsLanguageChanged(object sender, EventArgs e)
        {
            if (Dispatcher.CheckAccess()) ExperimentsCard.Refresh();
            else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(ExperimentsCard.Refresh));
        }
    }
}
