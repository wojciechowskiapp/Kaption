using GI_Subtitles.Core.Settings;

namespace GI_Subtitles.Views
{
    public partial class SettingsWindow
    {
        private void InitializeQuickTranslateCard() =>
            QuickTranslateCard.DataContext = new QuickTranslateCardViewModel(ConfigSettingsStore.Instance);
    }
}
