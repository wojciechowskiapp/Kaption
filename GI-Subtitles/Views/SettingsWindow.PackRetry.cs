using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Security;
using GI_Subtitles.Services.Translation;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    public partial class SettingsWindow
    {
        /// <summary>The connection is announced before names resolve.</summary>
        internal TimeSpan NetworkSettle { get; init; } = TimeSpan.FromSeconds(4);

        internal Func<Task> FetchGameData { get; init; }

        // UI thread only. Null means success,
        // an empty list means the load failed for another reason.
        private IReadOnlyList<string> _unreadableFiles;
        private bool _packRetryRunning;
        private volatile TaskCompletionSource _firstLoad;

        internal bool PackUnreadable => _unreadableFiles != null && !IsMatcherReady;
        internal bool PackDamaged => PackUnreadable && _unreadableFiles.Count > 0;

        private async Task<bool> ShowLoadFailedAsync(TranslationStackRequest request, Func<bool> isCurrent, bool onlyDamaged = false)
        {
            var unreadable = await Task.Run(() => TranslationStackBuilder.UnreadableFiles(request));
            if (onlyDamaged && unreadable.Count == 0) return false;
            await TryInvokeAsyncUnlessClosing(() =>
            {
                DownloadProgressBar.Visibility = System.Windows.Visibility.Collapsed;
                if (!isCurrent()) return;
                _unreadableFiles = unreadable;
                _indexBuildStartedUtc = null;
                Status.Content = L("shell_Card_PackUnreadable", "Kaption couldn't read the subtitles");
                UpdateDashboardStatus();
            });
            return true;
        }

        // Serialize retries on the UI thread.
        // Only move unreadable files while online and restore them if replacement fails.
        internal async Task RetryPackAsync()
        {
            if (_packRetryRunning) return;
            _packRetryRunning = true;
            UpdateDashboardStatus();
            try
            {
                if (_firstLoad is { } start) await start.Task;   // it may still bring the subtitles
                if (IsMatcherReady || ActiveLocalPair != null || LocalIndexUnavailable) return;
                _bootstrapPackStatus = null;
                bool failed = _unreadableFiles != null;
                IReadOnlyList<string> broken = _online && failed ? _unreadableFiles : [];
                await Task.Run(async () =>
                {
                    if (failed) DeleteBuiltFiles();
                    var aside = MoveAside(broken);
                    bool replaced = false;
                    try { await (FetchGameData ?? EnsureGameDataReadyAsync)(); }
                    finally { replaced = DropOrPutBack(aside); }
                    // A fresh download that still fails needs a visible
                    // error instead of another automatic download.
                    await CheckDataAsync(repair: broken.Count == 0 ? RepairStage.Allowed : replaced ? RepairStage.Done : RepairStage.Failed);
                });
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Pack retry failed: {ex.Message}");
            }
            finally
            {
                _packRetryRunning = false;
                UpdateDashboardStatus();
            }
            await RefreshTranslationsAsync();
        }

        // Retry once on reconnect if there are still no subtitles.
        internal async Task RetryPackWhenBackOnlineAsync()
        {
            await Task.Delay(NetworkSettle);
            if (!_online || IsMatcherReady || LoadingWaits?.Invoke() == true || GameSwitchAwaitsRestart?.Invoke() == true
                || Dispatcher.HasShutdownStarted) return;
            Logger.Log.Info("The connection is back and no subtitles are loaded: trying the download once.");
            await RetryPackAsync();
        }

        // Delete only derived files that the next load rebuilds.
        private void DeleteBuiltFiles()
        {
            string dir = Path.Combine(dataDir, Game);
            if (!Directory.Exists(dir)) return;
            try
            {
                foreach (string pattern in new[] { $"TextMap{InputLanguage}_TextMap*", $"TextMap{OutputLanguage}_TextMap*" })
                    foreach (string file in Directory.GetFiles(dir, pattern))
                        if (Services.Data.GameDataPaths.IsBuiltFromMaps(Path.GetFileName(file))) TryDeleteFile(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The files are read by name: the retry goes on without the clean-up.
                Logger.Log.Warn($"Could not list {dir}, built files stay: {ex.Message}");
            }
        }

        /// <summary>The download step skips a file that is there, so a damaged one is renamed first.</summary>
        private List<(string File, string Aside)> MoveAside(IReadOnlyList<string> files)
        {
            var moved = new List<(string, string)>();
            foreach (string name in files)
                foreach (string file in new[] { name, _protectionService.GetProtectedPath(name) })
                {
                    if (!File.Exists(file)) continue;
                    try
                    {
                        File.Move(file, file + ".old", overwrite: true);
                        moved.Add((file, file + ".old"));
                    }
                    catch (Exception ex)
                    {
                        Logger.Log.Warn($"Pack retry: {Path.GetFileName(file)} is in use and stays: {ex.Message}");
                    }
                }
            return moved;
        }

        // Restore files that received no replacement because a read failure can be temporary.
        private bool DropOrPutBack(List<(string File, string Aside)> moved)
        {
            var replaced = moved.FindAll(m => _protectionHelper.FileExists(Path.ChangeExtension(m.File, ".json")));
            foreach (var (file, aside) in moved)
            {
                if (replaced.Contains((file, aside))) { TryDeleteFile(aside); continue; }
                try { File.Move(aside, file); }
                catch (Exception ex) { Logger.Log.Warn($"Pack retry: {Path.GetFileName(file)} could not be put back: {ex.Message}"); }
            }
            return moved.Count > 0 && replaced.Count == moved.Count;
        }

        public enum RepairStage
        {
            Allowed,
            // A freshly replaced file that still fails warrants an error report.
            Done,
            // Missing connectivity or disk space calls for player guidance,
            // not an error report.
            Failed,
        }

        // Preserve each pack until its replacement arrives so an interrupted repair can resume without data loss.
        // There is no overall timeout because the player has no working subtitles.
        private async Task RepairPacksAsync(TranslationStackRequest request, bool renew, IReadOnlyList<UnreadablePack> packs, int generation)
        {
            // Defer only to a newer load that actually produced subtitles.
            bool TakenOver() => _appliedGeneration > generation && IsMatcherReady;
            bool StillWanted() => !TakenOver() && MatchesStackSelection(request);
            string names = packs.Count == 0 ? "only what was built from the packs" : string.Join(", ", packs);
            Logger.Log.Warn($"Subtitles for {request.Game} cannot be read ({names}): replacing them.");
            await TryInvokeAsyncUnlessClosing(() =>
                Status.Content = L("Status_SubtitlesAgain", "The subtitle file on this PC can't be read. Downloading it again…"));

            foreach (var pack in packs)
            {
                var (replaced, status, missing) = await RefetchPackAsync(request, pack);
                if (replaced) continue;
                Logger.Log.Warn($"The {request.Game}/{pack.Language} pack was not replaced ({status}); the old file stays and the next sync tries again.");
                await NewerLoadsOverAsync(generation);
                await TryInvokeAsyncUnlessClosing(() =>
                {
                    if (!StillWanted()) return;
                    _bootstrapPackStatus = status;
                    _missingBytes = missing;
                });
                await ShowLoadFailedAsync(request, StillWanted);
                return;
            }
            // Never remove files while another load is building them.
            await NewerLoadsOverAsync(generation);
            bool takenOver = false, wanted = false;
            if (!await TryInvokeAsyncUnlessClosing(() => (takenOver, wanted) = (TakenOver(), StillWanted()))) return;
            if (takenOver)
            {
                Logger.Log.Info("A newer load brought the subtitles while the repair ran.");
                return;
            }
            // A new selection owns its built files and may need a separate repair.
            if (wanted) await Task.Run(DeleteBuiltFiles);
            await CheckDataAsync(renew && wanted, wanted ? RepairStage.Done : RepairStage.Allowed);
        }

        private async Task<(bool Replaced, DictionarySyncStatus Status, long Missing)> RefetchPackAsync(TranslationStackRequest request, UnreadablePack pack)
        {
            try
            {
                if (GameDataUpdateService.IsUpstreamMirrored(request.Game, pack.Language))
                {
                    // The public mirror's updater skips a file that is there.
                    var aside = MoveAside([Path.Combine(request.GameDirectory, $"TextMap{pack.Language}.json")]);
                    bool replaced = false;
                    GameDataUpdateResult update = null;
                    try { update = await new GameDataUpdateService().CheckAndUpdateAsync(request.Game, request.InputLanguage, pack.Language, CancellationToken.None); }
                    finally { replaced = DropOrPutBack(aside); }
                    if (replaced) return (true, DictionarySyncStatus.Ok, 0);
                    var (why, room) = GameDataBootstrapService.WhyMirrorFailed(update.Languages.FindLast(l => l.Error != null)?.Error, request.GameDirectory);
                    return (false, why, room);
                }
                if (App.LicenseService is not { } license) return (false, DictionarySyncStatus.NotSignedIn, 0);
                var sync = new DictionarySyncService(new KaptionApiClient(), license, FileProtectionFactory.Create());
                var result = await Task.Run(() => sync.SyncAsync(request.Game, pack.Language, CancellationToken.None, pack.Why));
                return (result.Downloaded > 0, result.Status == DictionarySyncStatus.Ok ? DictionarySyncStatus.Failed : result.Status, result.MissingBytes);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Repair of {request.Game}/{pack.Language} failed: {ex.Message}", ex);
                return (false, DictionarySyncStatus.Failed, 0);
            }
        }
    }
}
