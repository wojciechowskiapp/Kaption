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
    /// <summary>
    /// A new pack (or a refreshed TextMap) takes effect without a restart. The build is the start's own
    /// (<see cref="TranslationStackBuilder"/>); what is new here is that the running dictionary, matcher and dialogue
    /// context stay in use until the new ones are ready, and then change together between two ticks of the reading
    /// loop.
    /// </summary>
    public partial class SettingsWindow
    {
        /// <summary>Tag of the restart requests a reload settles when it applies.</summary>
        internal const string TranslationRestartTag = "translation";

        private readonly TranslationReloader _reloader;

        /// <summary>The free memory a reload is measured against. A test gives its own figure, or it depends on the PC it runs on.</summary>
        internal Func<long> AvailableMemory { get; init; } = ReloadMemoryGuard.AvailableBytes;

        /// <summary>
        /// Told after a reload applied: MainWindow keeps its own copies of the language pair (its background sync and
        /// the TextMap probe read them). Arguments: game, input language, output language.
        /// </summary>
        public Action<string, string, string> OnStackApplied;

        /// <summary>The sync task <see cref="Load"/> waited for before it built the stack; null when none was running yet.</summary>
        private Task _loadAwaitedSync;

        /// <summary>The scope a set of refreshed files needs: the dialogue graph reads TextMapEN, so that one changing rebuilds it too.</summary>
        internal static TranslationReloadScope ScopeFor(IEnumerable<(string Game, string Language)> updated) =>
            updated.Any(u => string.Equals(u.Language, "EN", StringComparison.OrdinalIgnoreCase))
                ? TranslationReloadScope.PackAndDialogue
                : TranslationReloadScope.Pack;

        /// <summary>
        /// Rebuilds the translation stack for the current selection while subtitles keep running on the old one.
        /// Safe from any thread; requests that arrive during a reload run once after it. Completes when it is done.
        /// </summary>
        internal Task ReloadTranslationAsync(TranslationReloadScope scope, string reason)
        {
            if (Dispatcher.HasShutdownStarted) return Task.CompletedTask;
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
            // A picker can still fail or be cancelled. Only a committed change or
            // another build supersedes the request whose result we are reporting.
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
                    Status.Content = L("Status_UpdatingSubtitles", "Updating the subtitles…");
                    // Nothing was ready before (a first download): the Start card says the index is being built.
                    if (!IsMatcherReady) MarkIndexBuildStarted();
                    // No context yet (the start's own load was superseded by this one): this reload has to prepare it.
                    if (ContextEngine == null) scope = TranslationReloadScope.PackAndDialogue;
                    return CreateStackRequest(renew: false, live: true, dictionaryProgress: null, matcherProgress: progress);
                });
                RamDiag.LogCheckpoint("before reload");

                // V6 covers every local source. The compatibility reader has separate Japanese
                // and Latin recognizers and cannot be replaced while OCR is processing a frame.
                if ((request.LocalPair != null || ActiveLocalPair != null) &&
                    ReaderMustRestart(this.engine?.ModelName, request.Source))
                {
                    await VerifyBeforeRestartAsync();
                    return false;
                }

                // Two stacks are alive while the new one is built: with too little free memory the game would pay for it.
                long lines = Math.Max(contentDict.Count, request.LocalPair?.Count ?? 0);
                if (ActiveLocalPair != null && request.LocalPair == null)
                {
                    // The running local index says nothing about the destination.
                    // A plain map needs at least six bytes per JSON pair. For a
                    // full or protected pack use the largest measured build plus headroom.
                    const long fullPack = 650_000;
                    var source = new System.IO.FileInfo(System.IO.Path.Combine(request.GameDirectory,
                        $"TextMap{request.InputLanguage}.json"));
                    long packLines = source.Exists && source.Length > 0 ? Math.Min(fullPack, source.Length / 6 + 1) : fullPack;
                    lines = Math.Max(lines, packLines);
                }
                long available = AvailableMemory();
                // A local exact index needs the strings and lookup entries, not SymSpell or the graph.
                // Keep the same headroom for the game and use the pack guard for all ordinary reloads.
                long estimate = lines * ReloadMemoryGuard.BytesPerLine;
                bool fits = ReloadMemoryGuard.Fits(lines, available);
                if (request.LocalPair is { ExactOnly: true } pair)
                {
                    estimate = pair.EstimatedExactBytes();
                    fits = available >= estimate + ReloadMemoryGuard.HeadroomBytes;
                }
                if (!fits)
                {
                    Logger.Log.Warn($"Translation reload not started: the new index needs about {estimate >> 20:N0} MB beside the running stack, {available >> 20:N0} MB can be taken. A restart applies it.");
                    await VerifyBeforeRestartAsync();
                    return false;
                }

                stack = await Task.Run(() => TranslationStackBuilder.Build(request));
                // A pack that reads empty is a failed update, not a new pack: the running one stays.
                if (stack.Dictionary.Count == 0 && contentDict.Count > 0)
                    throw new InvalidOperationException("the rebuilt dictionary is empty");

                IGameDialogueContext engine = null;
                if (scope == TranslationReloadScope.PackAndDialogue && request.LocalPair?.ExactOnly != true &&
                    (request.LocalPair == null || HasLocalDialogueFiles(request.GameDirectory)))
                {
                    engine = await Task.Run(async () =>
                    {
                        var prepared = await PrepareContextAsync(request.Game, request.GameDirectory,
                            $"{request.GameDirectory}\\TextMapEN.json", progress, allowDownload: request.LocalPair == null);
                        // Materialised here, off the reading loop: the first line after the swap must not pay for the graph.
                        if (prepared != null) await prepared.WarmUpAsync();
                        return prepared;
                    });
                    if (engine == null)
                    {
                        // The app is closing or the game was switched meanwhile: nothing to apply.
                        try { stack.Matcher?.Dispose(); } catch { /* best-effort */ }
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
                // Published (or discarded by the swap itself): the matcher is no longer this method's to dispose.
                stack = null;
                RamDiag.LogCheckpoint("after reload");
                return applied;
            }
            catch (LocalMapException error)
            {
                stack?.Matcher?.Dispose();
                if (!Dispatcher.HasShutdownStarted)
                    await Dispatcher.InvokeAsync(() =>
                    {
                        finished = true;
                        if (!IsCurrent()) return;
                        _indexBuildStartedUtc = null;
                        // Restarting cannot repair the current index. Keep unrelated
                        // restart requests, including a game or input switch.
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
                // The next start downloads an unreadable pack again and a held file is let go, so those are a Warn;
                // anything else is something a person should look at.
                if (CryptoFailure.IsCryptographic(cause) || CryptoFailure.IsDamaged(cause) || SafeFile.IsHeld(cause)) Logger.Log.Warn($"Translation reload failed (the running subtitles stay): {cause.Message}", cause);
                else Logger.Log.Error($"Translation reload failed (the running subtitles stay): {cause.Message}", cause);
                try { stack?.Matcher?.Dispose(); } catch { /* best-effort */ }
                if (!Dispatcher.HasShutdownStarted)
                {
                    bool firstLoad = false;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        firstLoad = request is { LocalPair: null } && Matcher is not { EntryCount: > 0 };
                        if (firstLoad) finished = true;
                        else RestartIfCurrent();
                    });
                    // Nothing was running, so there is nothing a restart would add: the Start card offers the way out.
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

        /// <summary>The new pack could not be applied here; a new process still can. Routed like any restart prompt.</summary>
        private void RestartForUnappliedReload()
        {
            // The index build that was announced for a first pack is over, whatever came of it.
            if (!IsMatcherReady) _indexBuildStartedUtc = null;
            Status.Content = IsMatcherReady
                ? $"Ready - {contentDict.Count:N0} entries loaded"
                : L("Restart_Prompt_Title", "Restart to apply");
            PromptRestartForTranslationChange(TranslationRestartTag);
            UpdateDashboardStatus();
        }

        /// <summary>The swap, on the UI thread: dictionary, matcher and context change in one step, between two ticks.</summary>
        private bool ApplyLiveStack(BuiltStack stack, IGameDialogueContext engine, int generation, TranslationStackRequest built)
        {
            // The context's hot cache holds Polish lines of the old pack and is tried before the matcher: see TranslationStackSwap.
            if (!ApplyStack(stack, generation, built, engine, live: true)) return false;

            // The stack is live from here: a failure in the bookkeeping below must not look like a failed reload.
            try
            {
                SettleTranslationRestart();

                Status.Content = $"Ready - {contentDict.Count:N0} entries loaded";
                Logger.Log.Info($"Translation reload applied: {contentDict.Count:N0} entries for {built.Game}/{built.Source}→{built.Target}.");
                UpdateDashboardStatus();
                OnStackApplied?.Invoke(built.Game, built.InputLanguage, built.OutputLanguage);
                TryInvokeUnlessClosing(DisplayLocalFileDates);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Translation reload applied, but its follow-up failed: {ex.Message}");
            }
            return true;
        }

        /// <summary>
        /// The start's sync replaced a pack. <see cref="Load"/> waits for that task before it builds, so a matcher built
        /// after it already has the new files: only a later sync (a re-activation) or a build that did not wait needs a reload.
        /// </summary>
        private void TryReloadAfterStartupUpdate()
        {
            if (!IsLoaded ||
                App.StartupStatus != App.InitialStartupStatus.Ready ||
                !App.TranslationUpdateRequiresRestart)
                return;

            string summary = App.TranslationUpdateSummary;
            var updated = Shell.UpdateDetails.ParseSummary(summary).ToList();
            App.ClearTranslationUpdateRestart(summary);
            if (_loadAwaitedSync != null && ReferenceEquals(_loadAwaitedSync, App.InitialSyncTask))
            {
                Logger.Log.Info("The start's sync replaced a pack before the matcher was built: nothing to reload.");
                return;
            }
            _ = ReloadTranslationAsync(ScopeFor(updated), "a sync replaced a pack that was already loaded");
        }

        private void OnRestartRequestChanged()
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(new Action(UpdateDashboardStatus));
        }

        /// <summary>A Kaption window is in front: a restart dialog that was held back while a game was opens now, once.</summary>
        private void OnActivatedOwedRestartPrompt(object sender, EventArgs e)
        {
            if (!AppRestartPrompt.Router.DialogOwed) return;
            // Not inside the activation: the dialog is modal.
            Dispatcher.BeginInvoke(new Action(() => AppRestartPrompt.Router.OnKaptionActivated(this)), DispatcherPriority.Background);
        }
    }
}
