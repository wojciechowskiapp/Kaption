using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using GI_Subtitles.Core.UI;
using GI_Subtitles.Core.Runtime;
using GI_Subtitles.Services.Security;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Translation;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Keep the running stack until the replacement dictionary,
    // matcher and dialogue context can swap together between ticks.
    public partial class SettingsWindow
    {
        internal const string TranslationRestartTag = "translation";

        private readonly TranslationReloader _reloader;

        internal Func<long> AvailableMemory { get; init; } = ReloadMemoryGuard.AvailableBytes;

        // Notify MainWindow so background sync
        // and TextMap checks use the applied language pair.
        public Action<string, string, string> OnStackApplied;

        /// <summary>What the running stack was built for.</summary>
        private (string Game, string Input, string Output, LocalSubtitlePair Local) _appliedSelection;

        /// <summary>The start's sync, whose new files <see cref="Load"/> takes in by itself; null when none was running yet.</summary>
        private Task _loadAwaitedSync;

        // Changing TextMapEN invalidates the dialogue graph too.
        internal static TranslationReloadScope ScopeFor(IEnumerable<(string Game, string Language)> updated) =>
            updated.Any(u => string.Equals(u.Language, "EN", StringComparison.OrdinalIgnoreCase))
                ? TranslationReloadScope.PackAndDialogue
                : TranslationReloadScope.Pack;

        private TranslationReloadScope? _owedReload;

        // Requests from any thread during a reload share one follow-up build.
        internal Task ReloadTranslationAsync(TranslationReloadScope scope, string reason)
        {
            if (Dispatcher.HasShutdownStarted || !MatchesLoadedGame(Game)) return Task.CompletedTask;
            lock (_reloader)
            {
                if (InputChangePending)
                {
                    // The running subtitles stay as they are. Back on their language they catch up.
                    if (!(_owedReload >= scope)) _owedReload = scope;
                    return Task.CompletedTask;
                }
                if (_owedReload > scope) scope = _owedReload.Value;
                _owedReload = null;
            }
            return _reloader.RequestAsync(scope, reason);
        }

        private async Task<bool> RunReloadAsync(TranslationReloadScope scope, string reason)
        {
            using var load = BeginLoad();
            int generation = load.Generation;
            Logger.Log.Info($"Translation reload ({scope}): {reason}.");
            BuiltStack stack = null;
            TranslationStackRequest request = null;
            // A report still queued when the final status is written must not replace it.
            bool finished = false;
            // Only a committed change or another build supersedes the request.
            // A picker can still be cancelled.
            bool IsCurrent() => generation == Volatile.Read(ref _stackGeneration) && MatchesStackSelection(request);
            async Task VerifyBeforeRestartAsync()
            {
                if (request.LocalPair != null)
                    await Task.Run(() => request.LocalPair.VerifyForRestart(request.LocalPlayerName, request.UserName));
                await Dispatcher.InvokeAsync(RestartIfCurrent);
            }
            void RestartIfCurrent()
            {
                finished = true;
                if (IsCurrent()) RestartForUnappliedReload();
            }

            try
            {
                var progress = new Progress<(int percent, string message)>(p =>
                    Dispatcher.BeginInvoke(new Action(() => { if (!finished) Status.Content = p.message; })));
                request = await Dispatcher.InvokeAsync(() =>
                {
                    if (!MatchesLoadedGame(Game)) return null;
                    Status.Content = L("Status_UpdatingSubtitles", "Updating the subtitles…");
                    // Nothing was ready before (a first download): the
                    // Start card says the index is being built.
                    if (!IsMatcherReady) MarkIndexBuildStarted();
                    // A reload that supersedes startup must prepare its own context.
                    if (ContextEngine == null) scope = TranslationReloadScope.PackAndDialogue;
                    return CreateStackRequest(renew: false, live: true, dictionaryProgress: null, matcherProgress: progress);
                });
                if (request == null) return false;
                RamDiag.LogCheckpoint("before reload");

                // The compatibility reader has separate Japanese and Latin recognizers. Never swap during a read.
                // V6 handles every local source with one reader.
                if ((request.LocalPair != null || ActiveLocalPair != null) &&
                    ReaderMustRestart(this.engine?.ModelName, request.Source))
                {
                    await VerifyBeforeRestartAsync();
                    return false;
                }

                // Two stacks are alive while the new one is built: with too
                // little free memory the game would pay for it.
                long lines = Math.Max(contentDict.Count, request.LocalPair?.Count ?? 0);
                if (ActiveLocalPair != null && request.LocalPair == null)
                {
                    // Plain maps need at least six bytes per JSON pair.
                    // Budget protected packs from the largest measured build plus headroom.
                    const long fullPack = 650_000;
                    var source = new System.IO.FileInfo(System.IO.Path.Combine(request.GameDirectory,
                        $"TextMap{request.InputLanguage}.json"));
                    long packLines = source.Exists && source.Length > 0 ? Math.Min(fullPack, source.Length / 6 + 1) : fullPack;
                    lines = Math.Max(lines, packLines);
                }
                long available = AvailableMemory();
                // Local exact indexes omit SymSpell and the graph.
                // Still reserve memory for the game.
                long estimate = lines * ReloadMemoryGuard.BytesPerLine;
                // An imported file can hold far longer lines than a game's.
                if (request.LocalPair is { } pair) estimate = pair.ExactOnly ? pair.EstimatedExactBytes() : Math.Max(estimate, pair.EstimatedExactBytes());
                bool fits = available >= estimate + ReloadMemoryGuard.HeadroomBytes;
                if (!fits)
                {
                    Logger.Log.Warn($"Translation reload not started: the new index needs about {estimate >> 20:N0} MB beside the running stack, {available >> 20:N0} MB can be taken. A restart applies it.");
                    await VerifyBeforeRestartAsync();
                    return false;
                }

                stack = await Task.Run(() => TranslationStackBuilder.Build(request));
                // A pack that reads empty is a failed update,
                // not a new pack: the running one stays.
                if (stack.Dictionary.Count == 0 && contentDict.Count > 0)
                    throw new InvalidOperationException("the rebuilt dictionary is empty");

                IGameDialogueContext engine = null;
                if (scope == TranslationReloadScope.PackAndDialogue && request.LocalPair?.ExactOnly != true &&
                    (request.LocalPair == null || HasLocalDialogueFiles(request.GameDirectory)))
                {
                    engine = await Task.Run(async () =>
                    {
                        var prepared = await PrepareContextAsync(request.Game, request.GameDirectory,
                            $"{request.GameDirectory}\\TextMapEN.json", stack.Dictionary, progress, allowDownload: request.LocalPair == null);
                        // Materialised here, off the reading loop: the first line
                        // after the swap must not pay for the graph.
                        if (prepared != null) await prepared.WarmUpAsync();
                        return prepared;
                    });
                    if (engine == null)
                    {
                        stack = null;
                        if (!Dispatcher.HasShutdownStarted)
                        {
                            await Dispatcher.InvokeAsync(() =>
                            {
                                finished = true;
                                if (!IsMatcherReady) _indexBuildStartedUtc = null;
                                if (IsMatcherReady) Status.Content = $"Ready - {contentDict.Count:N0} entries loaded";
                                UpdateDashboardStatus();
                            });
                        }
                        return false;
                    }
                }

                bool applied = await Dispatcher.InvokeAsync(() =>
                {
                    finished = true;
                    return ApplyLiveStack(stack, engine, generation, request);
                });
                // Published (or discarded by the swap itself): the matcher
                // is no longer this method's to dispose.
                stack = null;
                RamDiag.LogCheckpoint("after reload");
                return applied;
            }
            catch (LocalMapException error)
            {
                if (!Dispatcher.HasShutdownStarted)
                    await Dispatcher.InvokeAsync(() =>
                    {
                        finished = true;
                        if (!IsCurrent()) return;
                        _indexBuildStartedUtc = null;
                        // Restart cannot repair this index.
                        // Preserve unrelated restart requests.
                        SettleTranslationRestart();
                        ShowLocalFailure(error.Reason, request?.LocalPair);
                    });
                return false;
            }
            catch (Exception ex) when (DispatcherShutdown.IsShutdownCancellation(ex, Dispatcher.HasShutdownStarted))
            {
                Logger.Log.Info("Translation reload abandoned: the app is closing.");
                return false;
            }
            catch (Exception ex)
            {
                var cause = (ex as TranslationDictionaryException)?.InnerException ?? ex;
                // Unreadable packs can recover on startup and file locks can clear.
                // Reserve error reports for other failures.
                if (CryptoFailure.IsCryptographic(cause) || CryptoFailure.IsDamaged(cause) || SafeFile.IsHeld(cause)) Logger.Log.Warn($"Translation reload failed (the running subtitles stay): {cause.Message}", cause);
                else Logger.Log.Error($"Translation reload failed (the running subtitles stay): {cause.Message}", cause);
                if (!Dispatcher.HasShutdownStarted)
                {
                    bool firstLoad = false;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        firstLoad = request is { LocalPair: null } && Matcher is not { EntryCount: > 0 };
                        if (firstLoad) finished = true;
                        else RestartIfCurrent();
                    });
                    // Nothing was running, so there is nothing a restart
                    // would add: the Start card offers the way out.
                    if (firstLoad) await ShowLoadFailedAsync(request, IsCurrent);
                }
                return false;
            }
        }

        private void SettleTranslationRestart()
        {
            if (_translationRestartPending && InputLanguage == _startedInput && GameSwitchAwaitsRestart?.Invoke() != true)
            {
                _translationRestartPending = false;
                if (OutputLangRestartHint != null) OutputLangRestartHint.Visibility = Visibility.Collapsed;
            }
            AppRestartPrompt.Router.Settle(TranslationRestartTag);
        }

        private void RestartForUnappliedReload()
        {
            if (!IsMatcherReady) _indexBuildStartedUtc = null;
            Status.Content = IsMatcherReady
                ? $"Ready - {contentDict.Count:N0} entries loaded"
                : L("Restart_Prompt_Title", "Restart to apply");
            PromptRestartForTranslationChange(TranslationRestartTag, keepReading: IsMatcherReady
                && _appliedSelection == (Game, InputLanguage, OutputLanguage, LocalSubtitlePair.Selected(Game, InputLanguage)));
            UpdateDashboardStatus();
        }

        private bool ApplyLiveStack(BuiltStack stack, IGameDialogueContext engine, int generation, TranslationStackRequest built)
        {
            // The context cache can return an old translation
            // before the new matcher sees the line.
            if (!ApplyStack(stack, generation, built, engine, live: true)) return false;

            // The stack is already live.
            // Later bookkeeping failures must not report a failed reload.
            try
            {
                SettleTranslationRestart();

                Status.Content = $"Ready - {contentDict.Count:N0} entries loaded";
                Logger.Log.Info($"Translation reload applied: {contentDict.Count:N0} entries for {built.Game}/{built.Source}→{built.Target}.");
                UpdateDashboardStatus();
                OnStackApplied?.Invoke(built.Game, built.InputLanguage, built.OutputLanguage);
                CharactersPage?.PackChanged();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Translation reload applied, but its follow-up failed: {ex.Message}");
            }
            return true;
        }

        // Startup loads its own downloads. Only later syncs need a reload here.
        private void TryReloadAfterStartupUpdate()
        {
            if (_firstLoad is not { Task.IsCompleted: true } ||
                App.StartupStatus != App.InitialStartupStatus.Ready ||
                !App.TranslationUpdateRequiresRestart)
                return;

            string summary = App.TranslationUpdateSummary;
            var updated = Shell.UpdateDetails.ParseSummary(summary).ToList();
            App.ClearTranslationUpdateRestart(summary);
            if (_loadAwaitedSync != null && ReferenceEquals(_loadAwaitedSync, App.InitialSyncTask))
                return;
            _ = ReloadTranslationAsync(ScopeFor(updated), "a sync replaced a pack that was already loaded");
        }

        private void OnRestartRequestChanged()
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(new Action(UpdateDashboardStatus));
        }

        private void OnActivatedOwedRestartPrompt(object sender, EventArgs e)
        {
            if (!AppRestartPrompt.Router.DialogOwed) return;
            // Not inside the activation: the dialog is modal.
            Dispatcher.BeginInvoke(new Action(() => AppRestartPrompt.Router.OnKaptionActivated(this)), DispatcherPriority.Background);
        }
    }
}
