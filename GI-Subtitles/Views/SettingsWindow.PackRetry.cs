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
    /// <summary>The Start card's way out of "no subtitles": the start's own download and load, run again without a restart.</summary>
    public partial class SettingsWindow
    {
        /// <summary>The connection is announced before names resolve.</summary>
        internal TimeSpan NetworkSettle { get; init; } = TimeSpan.FromSeconds(4);

        /// <summary>Fetches the selected game's missing files. A test gives its own: the app's asks the server.</summary>
        internal Func<Task> FetchGameData { get; init; }

        /// <summary>
        /// The files the last load could not read: the pack, or the game's own text. Empty when it failed for another
        /// reason, null when it did not fail. UI thread.
        /// </summary>
        private IReadOnlyList<string> _unreadableFiles;
        private bool _packRetryRunning;
        /// <summary>Completes when the start's own load is over, whatever came of it; null before it began.</summary>
        private volatile TaskCompletionSource _firstLoad;

        internal bool PackUnreadable => _unreadableFiles != null && !IsMatcherReady;
        /// <summary>With <see cref="PackUnreadable"/>: a file is damaged, so downloading it again is what helps.</summary>
        internal bool PackDamaged => PackUnreadable && _unreadableFiles.Count > 0;

        /// <summary>
        /// The load that was to bring the subtitles failed: the card says so instead of "loading" for ever. False when
        /// <paramref name="onlyDamaged"/> and every file reads well.
        /// </summary>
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

        /// <summary>
        /// Downloads what is missing and loads it. One run at a time (UI thread); a file that cannot be read makes room
        /// for a new one, but only online, and comes back when none arrived.
        /// </summary>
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
                    // The download has just been tried: a file that still cannot be read gets the card, not a second one.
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

        /// <summary>The connection came back and there is nothing to translate with: one try without a click.</summary>
        internal async Task RetryPackWhenBackOnlineAsync()
        {
            await Task.Delay(NetworkSettle);
            if (!_online || IsMatcherReady || GameSwitchAwaitsRestart?.Invoke() == true || Dispatcher.HasShutdownStarted) return;
            Logger.Log.Info("The connection is back and no subtitles are loaded: trying the download once.");
            await RetryPackAsync();
        }

        /// <summary>What was built from the game's files: merged text, dictionary cache, the matcher's indexes. The load builds them again.</summary>
        private void DeleteBuiltFiles()
        {
            string dir = Path.Combine(dataDir, Game);
            if (!Directory.Exists(dir)) return;
            foreach (string pattern in new[] { $"TextMap{InputLanguage}_TextMap*", $"TextMap{OutputLanguage}_TextMap*" })
                foreach (string file in Directory.GetFiles(dir, pattern)) TryDeleteFile(file);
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

        /// <summary>A file with a replacement goes; the others come back, since a read that failed once may work later.</summary>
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

        /// <summary>What a load may do about a pack it cannot read.</summary>
        public enum RepairStage
        {
            /// <summary>Download it again.</summary>
            Allowed,
            /// <summary>It was replaced a moment ago: still unreadable is a fault to look at.</summary>
            Done,
            /// <summary>The download brought nothing (no internet, no room): the card says so, and nobody has to look.</summary>
            Failed,
        }

        /// <summary>
        /// Downloads the packs a load could not read and loads again. Each old file stays until its new one is in place,
        /// so a repair without internet loses nothing, and the next sync finishes it. No time limit: the player has no
        /// subtitles until this is done.
        /// </summary>
        private async Task RepairPacksAsync(TranslationStackRequest request, bool renew, IReadOnlyList<UnreadablePack> packs, int generation)
        {
            // Only a newer load that brought subtitles: one that read the old file meanwhile has failed.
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
            // One that still runs keeps the work, and what it is building.
            await NewerLoadsOverAsync(generation);
            bool takenOver = false, wanted = false;
            if (!await TryInvokeAsyncUnlessClosing(() => (takenOver, wanted) = (TakenOver(), StillWanted()))) return;
            if (takenOver)
            {
                Logger.Log.Info("A newer load brought the subtitles while the repair ran.");
                return;
            }
            // Another selection by now: the built files on the disk are its own, and it may still need a repair of its own.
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
