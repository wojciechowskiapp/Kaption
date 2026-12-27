using System;
using GI_Subtitles.Core.Config;

namespace GI_Subtitles.Views
{
    /// <summary>The farm card's link to Settings › Characters: MainWindow shows the card, the page holds its settings.</summary>
    public partial class SettingsWindow
    {
        /// <summary>Set by MainWindow: shows today's farm card (the block's "Show the card").</summary>
        public Action OnShowFarmCard { get; set; }

        /// <summary>After "Don't show" on the card: the block's switch follows.</summary>
        internal void RefreshFarmBlock() => CharactersPage?.FarmBlock.Refresh(Config.Get("Game", Game) ?? "Genshin");

        /// <summary>The UID or the server changed: Start's Today block and its build card row show it.</summary>
        internal void OnPlayerChanged()
        {
            RefreshBuildCardMemory();
            if (IsVisible) RefreshTodayBlock();
        }

        /// <summary>"Add UID" on the card: the Characters page with the UID field open and focused.</summary>
        internal void ShowFarmBlockUid()
        {
            ShowCharactersPage();
            CharactersPage?.FarmBlock.Refresh(Config.Get("Game", Game) ?? "Genshin");
            CharactersPage?.OpenFarmSettings(focusUid: true);
        }
    }
}
