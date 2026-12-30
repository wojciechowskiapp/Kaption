using System;
using System.Threading.Tasks;
using GI_Subtitles.Services.Automation;
using GI_Subtitles.Services.Startup;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    public partial class MainWindow
    {
        private static readonly TimeSpan LoadPatience = TimeSpan.FromSeconds(30);
        private LoadOnDemand _loading = new(waits: false);

        private void InitLoading(bool quietStart)
        {
            _loading = new LoadOnDemand(quietStart && App.GameSwitchedTo == null);
            data.LoadingWaits = () => _loading.Waits;
            data.IsVisibleChanged += (_, _) => { if (data.IsVisible) NeedLoaded("the app window opened"); };
            if (_loading.Waits) Logger.Log.Info("In the tray and no game: the reader and the subtitles load when they are needed.");
        }

        private void NeedLoaded(string why)
        {
            if (!_loading.Need(Environment.TickCount64)) return;
            Logger.Log.Info($"Loading the reader and the subtitles: {why}.");
            LoadSubtitles();
            KickOffEngineInit();
        }

        // Load also downloads missing files.
        // Waiting for them would leave new installs without a matcher.
        private void LoadSubtitles() => Task.Run(async () => await data.Load());

        /// <summary>True: what the player asked for follows by itself once everything is loaded.</summary>
        private bool LoadFirst(Action then)
        {
            bool waited = _loading.Waits;
            NeedLoaded("the player asked for it");
            if (waited) _ = AfterLoadingAsync(then);
            return waited;
        }

        private async Task AfterLoadingAsync(Action then)
        {
            for (long start = Environment.TickCount64; Environment.TickCount64 - start < LoadPatience.TotalMilliseconds; await Task.Delay(100))
                if (ReaderUsable && data.IsMatcherReady) break;
            if (!Dispatcher.HasShutdownStarted) then();   // its gates say what is still missing
        }

        // The graphics driver returns its share only when the process ends, so Kaption starts again in the tray.
        private void LetGoAfterPlay(bool gameRuns)
        {
            long now = Environment.TickCount64;
            if (gameRuns) NeedLoaded("the game runs");
            else if (OCRTimer.IsEnabled || data?.IsVisible == true || _gameGateBypassedThisSession) _loading.Need(now);
            else if (_loading.Unused(now) && MayRestart())
            {
                Logger.Log.Info("The game has been closed for a while: starting again in the tray to free the memory.");
                if (!App.StartAgain(StartupArguments.InTheTray)) _loading.Need(now);
            }
        }
    }
}
