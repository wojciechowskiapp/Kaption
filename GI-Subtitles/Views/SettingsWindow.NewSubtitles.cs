using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Translation;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    /// <summary>Subtitles published while Kaption is open: fetched and put in use without a restart.</summary>
    public partial class SettingsWindow
    {
        private SubtitleWatch _subtitleWatch;
        private SubtitleWatch Subtitles => _subtitleWatch ??= new SubtitleWatch(() => IsOcrRunning?.Invoke() == true, CheckForNewSubtitlesAsync);
        private readonly CancellationTokenSource _subtitleWatchStop = new();

        /// <summary>Starts looking once the start's own download is over. UI thread.</summary>
        internal async void StartSubtitleWatch()
        {
            if (App.LicenseService == null) return;   // the end-to-end suite runs without an account
            try
            {
                if (App.InitialSyncTask is { } start) await start;
                await Subtitles.RunAsync(App.InitialSyncComplete, _subtitleWatchStop.Token);
            }
            catch (OperationCanceledException) { /* the app is closing */ }
            catch (Exception ex) { Logger.Log.Error($"The subtitle watch stopped: {ex}"); }
        }

        /// <summary>One look for new files. Says nothing to the player by itself; false when something did not answer.</summary>
        internal async Task<bool> CheckForNewSubtitlesAsync(bool retry, CancellationToken ct)
        {
            if (UsesOtherFiles()) return true;
            var license = App.LicenseService;
            if (license is { IsActivated: false, IsSignedOut: false }) await license.ConfirmSessionAsync(App.SessionAnswerLimit);
            if (!IsMatcherReady)
            {
                await RetryPackAsync();
                return IsMatcherReady || PackAvailability.IsComing(Game, OutputLanguage);
            }

            string game = Game, input = InputLanguage, output = OutputLanguage;
            var found = await Task.Run(() => SubtitleRefresh.RunAsync(license, game, input, output, force: retry, ct), ct);
            if (found.Updated.Count == 0) return found.Complete;

            Logger.Log.Info($"New subtitles while running: {string.Join(", ", found.Updated.Select(u => $"{u.Game}/{u.Language}"))}.");
            await Subtitles.ReadingStopsAsync(ct);   // the player may have started meanwhile
            // Hours may have passed: what was fetched is on the disk for whatever loads that game or language next.
            if (UsesOtherFiles() || (game, input, output) != (Game, InputLanguage, OutputLanguage)) return found.Complete;
            // Two stacks do not fit beside a game on a small PC. A fix can wait for the next start without a word; a new
            // story is worth the restart request the reload makes.
            if (!found.NewGameVersion && !ReloadMemoryGuard.Fits(contentDict.Count, AvailableMemory()))
                Logger.Log.Info("Too little free memory to load them beside the running ones: the next start uses them.");
            else
                await ReloadTranslationAsync(ScopeFor(found.Updated), "new subtitles were published");
            await RefreshTranslationsAsync();
            return found.Complete;
        }

        /// <summary>Another game waits for the restart, or the player reads their own files: nothing of what would come is in use here.</summary>
        private bool UsesOtherFiles() =>
            GameSwitchAwaitsRestart?.Invoke() == true || ActiveLocalPair != null || LocalSubtitlePair.Selected(Game, InputLanguage) != null;
    }
}
