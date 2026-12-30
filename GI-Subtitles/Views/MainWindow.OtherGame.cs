using System;
using System.Windows.Interop;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Startup;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    public partial class MainWindow
    {
        private readonly OtherGameWatch _otherGame = new(App.GameSwitchedTo);
        private volatile string _otherGameSeen;

        private string LoadedGameId => GameRegionProfile.Get(Game).GameId ?? Game;

        private bool IsLoadedGame(string gameId) => string.Equals(gameId, LoadedGameId, StringComparison.OrdinalIgnoreCase);

        private void WatchOtherGame(string front, bool selectedRuns)
        {
            string loaded = LoadedGameId;
            if (front != null && !IsLoadedGame(front)) _otherGameSeen = front;
            // A pending switch belongs to the selected game.
            // A third game must never override the player's choice.
            bool pending = GameSwitchPending();
            if (pending && !string.Equals(front, GameRegionProfile.Get(Config.Get("Game", "Genshin")).GameId, StringComparison.OrdinalIgnoreCase))
                front = null;
            string target = _otherGame.Look(loaded, front, loadedRuns: selectedRuns && !pending, MayRestartForGame());
            if (target == null) return;

            string name = GameRegionProfile.DisplayNameOf(target);
            // Subtitles the player started by hand keep running after their game is closed.
            StopForOtherGame();
            Config.Set("Game", target);
            Logger.Log.Info($"Game switch: {name} is in front and {GameRegionProfile.DisplayNameOf(loaded)} is not running; starting again with its subtitles.");
            if (!App.StartAgain(StartupArguments.AfterGameSwitch(target)))
                Logger.Log.Warn("Game switch: Windows did not start the new copy; the Start card offers the restart.");
        }

        private bool MayRestartForGame() =>
            Config.Get(SettingsWindow.AutoSwitchGameKey, true)
            && _areaMode != DialogueAreaMode.Exact         // Only the player may move an exact frame.
            && MayRestart();

        private bool MayRestart() =>
            (Config.Get("SetupCompleted", false) || Config.Get("SetupDismissed", false))
            && !Config.SettingsUnreadable                  // the choice would not be kept
            && !Common.E2EMode.IsActive
            && App.LicenseService?.IsActivated == true
            && App.StartupStatus != App.InitialStartupStatus.DownloadingTranslations
            && data?.IsDownloadingPack != true
            // A game streamed from the cloud has no process here,
            // so with subtitles on nothing says it was closed.
            && !(OCRTimer.IsEnabled && (_gameGateBypassedThisSession || Config.Get("DevSkipGameGate", false)))
            && !ChooseRegion && !_quickTranslateBusy
            && !ComponentDispatcher.IsThreadModal          // a dialog is open: a question or a note being written
            && _suggestFixWindow == null && _setupWindow == null && _playerChat == null
            && string.IsNullOrWhiteSpace(_chatModel?.Draft); // text no restart would bring back

        // A tray restart leaves no visible window, so announce the switch once.
        private void SayGameSwitched()
        {
            if (App.GameSwitchedTo == null) return;
            if (!IsLoadedGame(App.GameSwitchedTo))
            {
                Logger.Log.Warn($"Game switch: {App.GameSwitchedTo} was asked for, but the choice was not kept; {Game} is loaded again.");
                return;
            }
            notify?.ShowBalloonTip(
                string.Format(LocalizedString("GameSwitch_Tray_Title", "Switched to {0}"), GameRegionProfile.DisplayNameOf(Game)),
                LocalizedString("GameSwitch_Tray_Body", "You opened this game, so Kaption is loading its subtitles. You can turn this off under Subtitles."));
        }
    }
}
