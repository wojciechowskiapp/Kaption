using System;
using GI_Subtitles.Core.Config;

namespace GI_Subtitles.Views
{
    public partial class SettingsWindow
    {
        public Action OnShowFarmCard { get; set; }

        internal void RefreshFarmBlock() => CharactersPage?.FarmBlock.Refresh(Config.Get("Game", Game) ?? "Genshin");

        // Changes to the UID or server also affect Today's data and the build card.
        internal void OnPlayerChanged()
        {
            RefreshBuildCardMemory();
            if (IsVisible) RefreshTodayBlock();
        }

        internal void ShowFarmBlockUid()
        {
            ShowCharactersPage();
            CharactersPage?.FarmBlock.Refresh(Config.Get("Game", Game) ?? "Genshin");
            CharactersPage?.OpenFarmSettings(focusUid: true);
        }
    }
}
