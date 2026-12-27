// ─────────────────────────────────────────────────────────────────────────────
//  GameDataBootstrapService.cs
//  ---------------------------------------------------------------------------
//  First-run / self-heal orchestrator. Before this service existed, fresh
//  installs landed in a state where:
//    - TextMapEN.json was never downloaded (legacy "Pobierz dane" button was
//      the only trigger and users didn't know to click it).
//    - TextMapPL.gisub was downloaded by DictionarySync to a sibling folder
//      the matcher never read (the `paid-dicts\<game>\` path vs the
//      `<Game>\` path that VoiceContentHelper scanned).
//    - The matcher was therefore null forever, and MainWindow emitted
//      "Matcher not loaded yet, skipping translation" every OCR tick.
//
//  This service is the single entry point for "get me to a state where the
//  matcher can load". It's idempotent — safe to run on every launch — and
//  does the minimum work: conditional-GET against GitHub for public data,
//  DictionarySync against R2 for proprietary data. Both writes land at the
//  canonical `%APPDATA%\Kaption\<Game>\` location defined in
//  <see cref="GameDataPaths"/>.
//
//  Threading:
//    * All methods async, safe from any thread.
//    * Reports progress via <see cref="IProgress{T}"/>, not WPF bindings, so
//      the service has no UI dependency.
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Security;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Services.Network;

namespace GI_Subtitles.Services.Data
{
    /// <summary>Summary of what the bootstrap actually did this pass.</summary>
    public sealed class GameDataBootstrapResult
    {
        /// <summary>Everything the matcher needs is on disk after this run.</summary>
        public bool Ready { get; internal set; }

        /// <summary>True if the input-language TextMap was downloaded (or refreshed).</summary>
        public bool InputDownloaded { get; internal set; }

        /// <summary>True if the output-language pack was downloaded (or refreshed).</summary>
        public bool OutputDownloaded { get; internal set; }

        /// <summary>True if the dialogue-graph auxiliary files were downloaded/rebuilt on this pass.</summary>
        public bool GraphDownloaded { get; internal set; }

        /// <summary>Human-readable reason when <see cref="Ready"/> is false.</summary>
        public string FailureReason { get; internal set; }

        /// <summary>How the translation-pack sync ended when it left no pack, for a localized line (DictionarySyncNotice).</summary>
        public DictionarySyncStatus? PackStatus { get; internal set; }

        /// <summary>With <see cref="DictionarySyncStatus.DiskFull"/>: how much more free space the download takes.</summary>
        public long MissingBytes { get; internal set; }
    }

    /// <summary>
    /// Ensures all per-game data files the matcher depends on are present
    /// before SettingsWindow.CheckDataAsync tries to build an OptimizedMatcher.
    /// </summary>
    public sealed class GameDataBootstrapService
    {
        private static readonly TimeSpan StepBudget = TimeSpan.FromMinutes(10);

        /// <summary>The caller's token plus a 10-minute deadline, for a step that may not hold the player up.</summary>
        private static CancellationTokenSource Budget(CancellationToken ct)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(StepBudget);
            return cts;
        }

        /// <summary>Why a public mirror's download left no file, for the player's line; null when nobody said.</summary>
        internal static (DictionarySyncStatus Status, long Missing) WhyMirrorFailed(Exception ex, string dir) =>
            // The mirrors list no size: Genshin's text is the largest at about 70 MB.
            SafeFile.IsDiskFull(ex) ? (DictionarySyncStatus.DiskFull, SafeFile.MissingOr(ex, dir, 70L << 20, 70L << 20))
                // A host that answers 404 or 503 is a failed download, not a PC without internet.
                // A connection lost while the file comes in throws the last two.
                : SafeFile.Any(ex, e => e is System.Net.Http.HttpRequestException { StatusCode: null } or ApiUnavailableException
                    or System.Net.Http.HttpIOException or System.Net.Sockets.SocketException) ? (DictionarySyncStatus.Offline, 0)
                : (DictionarySyncStatus.Failed, 0);

        private static void FailedOn(GameDataBootstrapResult result, Exception ex, string game) =>
            (result.PackStatus, result.MissingBytes) = WhyMirrorFailed(ex, GameDataPaths.GameDir(game));

        private static void LogThrown(GameDataBootstrapResult result, Exception ex, string message)
        {
            // A busy or failing host heals itself, and so does a cancelled or timed-out download; a 404 means the file moved, and that a person should see.
            var busy = SafeFile.Any(ex, e => e is OperationCanceledException || e is System.Net.Http.HttpRequestException { StatusCode: var code } && (int?)code is 408 or 429 or >= 500);
            if (busy || result.PackStatus is DictionarySyncStatus.DiskFull or DictionarySyncStatus.Offline) Logger.Log.Warn(message);
            else Logger.Log.Error(message);
        }

        private readonly LicenseService _license;
        private readonly IFileProtectionService _protector;

        public GameDataBootstrapService(LicenseService license, IFileProtectionService protector)
        {
            _license = license ?? throw new ArgumentNullException(nameof(license));
            _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        }

        /// <summary>
        /// Idempotent: ensures that after return, the matcher has enough data
        /// on disk to build an index for the <paramref name="game"/> /
        /// <paramref name="inputLang"/> → <paramref name="outputLang"/> triple.
        ///
        /// Order of operations (each step is a no-op when the file is already
        /// current, so repeated calls are cheap):
        ///   1. Public input-language TextMap from GitHub (GameDataUpdateService)
        ///      — skipped for games with no upstream mirror, where the gamedata
        ///      bundle in step 3 is the source and step 1's check is deferred
        ///      until after it has run.
        ///   2. Public output-language TextMap from GitHub — only if the
        ///      language is mirrored upstream (DE/ES/FR/…, not PL).
        ///   3. Proprietary output-language <c>.gisub</c> from R2 — only for
        ///      languages the backend serves (currently PL) — then the gamedata
        ///      bundle, which for ZZZ also carries TextMapEN.json.
        ///
        /// Returns a <see cref="GameDataBootstrapResult"/>; Ready=false when
        /// something was downloaded but the output-language TextMap is still
        /// missing on disk (e.g. the user's tier doesn't include the pack).
        /// </summary>
        public async Task<GameDataBootstrapResult> EnsureReadyAsync(
            string game,
            string inputLang,
            string outputLang,
            IProgress<(int percent, string message)> progress,
            CancellationToken ct)
        {
            var result = new GameDataBootstrapResult();

            if (string.IsNullOrWhiteSpace(game) || string.IsNullOrWhiteSpace(inputLang) || string.IsNullOrWhiteSpace(outputLang))
            {
                result.FailureReason = "Game / input / output language not configured.";
                Logger.Log.Warn($"Bootstrap: skipped — {result.FailureReason}");
                return result;
            }

            GameDataPaths.EnsureGameDir(game);

            // Deadlines (KAPTION-DESKTOP-6: a 10-minute cap on the whole bootstrap cut a slow pack download off).
            // What the player needs and does not have yet (the pack; the bundle where it carries the input TextMap)
            // streams from R2 through KaptionApiClient's 30-second stall watchdog on the caller's token only, so a
            // slow download that keeps moving finishes. The public mirrors' downloader has no stall watchdog (its
            // HttpClient timeout ends at the headers): its steps keep a budget. Optional work (a refresh of a pack on
            // disk, the bundle where it is not the only source of the input TextMap) shares one 10-minute budget,
            // started at the first optional step, so a first install's long pack download does not use it up.
            using var mirrorCts = Budget(ct);
            using var optionalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bool optionalStarted = false;
            CancellationToken Optional()
            {
                if (!optionalStarted) { optionalStarted = true; optionalCts.CancelAfter(StepBudget); }
                return optionalCts.Token;
            }

            // ── Step 1: input TextMap ────────────────────────────────────
            //
            // Two sources exist, and which one applies is decided by
            // GameDataUpdateService.IsUpstreamMirrored — the single predicate
            // that also stops two writers ever racing for this file:
            //
            //   mirrored     → a public mirror is authoritative (Genshin, HSR).
            //                  Fetch it here, and a still-missing file after
            //                  the fetch is fatal: nothing later in this method
            //                  can produce one.
            //   not mirrored → the gamedata bundle carries it (ZZZ, whose
            //                  dialogue ids are minted by
            //                  the gamedata builder and exist in no
            //                  upstream file). That bundle arrives in step 3,
            //                  so failing here would guarantee we never get it
            //                  — the exact "installs cleanly, resolves nothing"
            //                  shape this pipeline is built to avoid.
            //
            // The post-step-3 re-check below is what makes the second branch
            // safe: we still refuse to report Ready without the file, we just
            // ask the question after the source that provides it has run.
            bool inputMirrored = GameDataUpdateService.IsUpstreamMirrored(game, inputLang);
            progress?.Report((5, $"Checking input language ({inputLang})..."));
            bool haveInput = File.Exists(GameDataPaths.TextMapJson(game, inputLang));
            Exception mirrorError = null;

            if (!inputMirrored)
            {
                Logger.Log.Info(
                    $"Bootstrap: {game}/{inputLang.ToUpperInvariant()} has no upstream mirror — " +
                    $"TextMap{inputLang.ToUpperInvariant()}.json ships inside the gamedata bundle " +
                    (haveInput ? "(already installed)." : "(step 3 will install it)."));
            }
            else if (!haveInput)
            {
                progress?.Report((10, $"Downloading {inputLang} language data..."));
                Logger.Log.Info($"Bootstrap: input TextMap{inputLang.ToUpperInvariant()}.json missing — fetching from GitHub.");
                try
                {
                    var updater = new GameDataUpdateService();
                    var update = await updater.CheckAndUpdateAsync(game, inputLang, outputLang: null, mirrorCts.Token).ConfigureAwait(false);
                    mirrorError = update.Languages.Find(l => l.Error != null)?.Error;
                    result.InputDownloaded = File.Exists(GameDataPaths.TextMapJson(game, inputLang));
                }
                catch (Exception ex)
                {
                    result.FailureReason = $"Input download failed: {ex.Message}";
                    FailedOn(result, ex, game);
                    LogThrown(result, ex, $"Bootstrap: input download threw: {ex.Message}");
                    return result;
                }
            }
            else
            {
                if (Logger.IsDebugEnabled)
                {
                    Logger.Log.Debug($"Bootstrap: input TextMap{inputLang.ToUpperInvariant()}.json already present.");
                }
            }

            if (inputMirrored && !File.Exists(GameDataPaths.TextMapJson(game, inputLang)))
            {
                result.FailureReason = $"Could not obtain TextMap{inputLang.ToUpperInvariant()}.json from upstream.";
                FailedOn(result, mirrorError, game);
                Logger.Log.Warn($"Bootstrap: {result.FailureReason}");
                return result;
            }

            // ── Step 2: output TextMap — route depends on whether the
            //    language is mirrored publicly. For Polish and any future
            //    Kaption-exclusive language, DictionarySync (R2) is the
            //    only source. For DE/ES/FR/etc., GitHub is authoritative.
            progress?.Report((35, $"Checking output language ({outputLang})..."));

            bool haveOutput = GameDataPaths.HasAnyTextMap(game, outputLang);
            bool mirrored = GameDataUpdateService.IsUpstreamMirrored(game, outputLang);

            if (!haveOutput)
            {
                if (mirrored)
                {
                    progress?.Report((45, $"Downloading {outputLang} language data..."));
                    Logger.Log.Info($"Bootstrap: output TextMap{outputLang.ToUpperInvariant()} missing — fetching from GitHub (mirrored).");
                    try
                    {
                        var updater = new GameDataUpdateService();
                        var update = await updater.CheckAndUpdateAsync(game, inputLang, outputLang, mirrorCts.Token).ConfigureAwait(false);
                        result.OutputDownloaded = GameDataPaths.HasAnyTextMap(game, outputLang);
                        if (!result.OutputDownloaded)
                        {
                            result.FailureReason = $"Could not obtain TextMap{outputLang.ToUpperInvariant()}.json from upstream.";
                            FailedOn(result, update.Languages.FindLast(l => l.Error != null)?.Error, game);
                            Logger.Log.Warn($"Bootstrap: {result.FailureReason} ({result.PackStatus})");
                            return result;
                        }
                    }
                    catch (Exception ex)
                    {
                        result.FailureReason = $"Output download failed: {ex.Message}";
                        FailedOn(result, ex, game);
                        LogThrown(result, ex, $"Bootstrap: mirrored output download threw: {ex.Message}");
                        return result;
                    }
                }
                else
                {
                    progress?.Report((55, $"Downloading {outputLang} translation pack..."));
                    Logger.Log.Info($"Bootstrap: output TextMap{outputLang.ToUpperInvariant()} missing and not mirrored — using DictionarySync (R2).");
                    try
                    {
                        var sync = new DictionarySyncService(
                            new KaptionApiClient(),
                            _license,
                            _protector);
                        var syncResult = await sync.SyncAsync(game, outputLang, ct).ConfigureAwait(false);
                        result.OutputDownloaded = syncResult.Downloaded > 0;

                        if (!GameDataPaths.HasAnyTextMap(game, outputLang))
                        {
                            // The sync ran and left no pack: a download that failed, no pack out yet, or no sign-in.
                            // Its own status says which (Kaption is free: never a tier).
                            var status = syncResult.Status == DictionarySyncStatus.Ok ? DictionarySyncStatus.Failed : syncResult.Status;
                            result.PackStatus = status;
                            result.MissingBytes = syncResult.MissingBytes;
                            result.FailureReason = DictionarySyncNotice.For(status)?.Fallback
                                                   ?? $"No {outputLang.ToUpperInvariant()} translation pack was installed.";
                            Logger.Log.Warn($"Bootstrap: no {outputLang.ToUpperInvariant()} pack installed ({status}).");
                            return result;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        Logger.Log.Info("Bootstrap: the translation-pack sync was cancelled.");
                        result.FailureReason = "Cancelled.";
                        return result;
                    }
                    catch (Exception ex)
                    {
                        Logger.Log.Error($"Bootstrap: DictionarySync threw: {ex.Message}", ex);
                        result.FailureReason = $"Translation-pack sync failed: {ex.Message}";
                        return result;
                    }
                }
            }
            else
            {
                // Already have the output on disk. Still opportunistically
                // refresh: GameDataUpdateService is throttled + conditional,
                // DictionarySync compares version IDs — both are cheap when
                // nothing has changed upstream.
                if (Logger.IsDebugEnabled)
                {
                    Logger.Log.Debug($"Bootstrap: output TextMap{outputLang.ToUpperInvariant()} already present; opportunistic refresh.");
                }
                try
                {
                    // Optional: the pack on disk works, so a newer one on a slow link must not hold up the matcher.
                    if (mirrored)
                    {
                        var updater = new GameDataUpdateService();
                        await updater.CheckAndUpdateAsync(game, inputLang, outputLang, Optional()).ConfigureAwait(false);
                    }
                    else
                    {
                        var sync = new DictionarySyncService(
                            new KaptionApiClient(),
                            _license,
                            _protector);
                        await sync.SyncAsync(game, outputLang, Optional()).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    // Refresh is opportunistic — don't fail the bootstrap on
                    // network wobble when we already have cached data.
                    Logger.Log.Warn($"Bootstrap: opportunistic refresh failed (non-fatal): {ex.Message}");
                }
            }

            // ── Step 3: gamedata bundle (prediction indexes) from R2 ──
            //
            // Since 2026-04-16: replaces the DialogGraphDownloader
            // runtime-rebuild path for users whose tier gets a published
            // bundle (all tiers today). GamedataSyncService pulls the
            // latest bundle for this game, splits into the 5 per-file
            // .gisub outputs DialogueContextEngine.Load already reads.
            //
            // If this step skips (no bundle published yet / offline /
            // unlicensed), DialogueContextEngine falls through to the
            // legacy DialogGraphDownloader.DownloadAndBuild path — it
            // only fires when the files don't exist, and the bundle
            // produces the same filenames, so the two paths are
            // mutually exclusive by construction.
            progress?.Report((75, "Checking dialogue prediction bundle..."));
            var bundleStatus = DictionarySyncStatus.Failed;
            try
            {
                var gamedataSync = new GamedataSyncService(
                    new KaptionApiClient(),
                    _license,
                    _protector);
                // Pair with the pack DictionarySync installed, so a release promoted
                // mid-startup can't hand us a bundle from a different version.
                string pairId = DictionarySyncService.GetInstalledFileVersionId(game, outputLang);
                // Needed where the bundle is the only source of the TextMap it carries (English, no upstream mirror)
                // and that file is missing; otherwise optional (prediction indexes, a refresh).
                bool bundleNeeded = !inputMirrored && !File.Exists(GameDataPaths.TextMapJson(game, "EN"));
                var gamedataResult = await gamedataSync.SyncAsync(game, bundleNeeded ? ct : Optional(), pairId, showProgress: bundleNeeded).ConfigureAwait(false);
                if (gamedataResult.Status != DictionarySyncStatus.Ok) bundleStatus = gamedataResult.Status;
                result.MissingBytes = gamedataResult.MissingBytes;
                result.GraphDownloaded = gamedataResult.Downloaded;

                if (gamedataResult.Failed)
                {
                    Logger.Log.Warn(
                        $"Bootstrap: gamedata sync failed ({gamedataResult.Message}) — " +
                        "DialogueContextEngine will fall back to GitHub/runtime build.");
                }
            }
            catch (Exception ex)
            {
                // Non-fatal. Prediction engine can still work off the
                // legacy path. Log so we can trace bundle adoption.
                Logger.Log.Warn($"Bootstrap: gamedata sync threw (non-fatal): {ex.Message}");
            }

            // ── Step 1 (deferred half): the bundle-carried input TextMap ──
            //
            // For a game with no upstream mirror, step 3 was the only source of
            // TextMap<Input>.json. Ask now. Without this the method would
            // happily report Ready with no way to resolve a single dialogue
            // hash, and the only symptom would be subtitles that never appear.
            if (!inputMirrored && !File.Exists(GameDataPaths.TextMapJson(game, inputLang)))
            {
                // Two very different causes land here and they need different
                // instructions. A bundle carries exactly ONE source language —
                // English, because EN is the key space the builder mints ids
                // for — so if TextMapEN.json is sitting there, the bundle
                // arrived fine and the user has simply picked a source language
                // this game cannot offer. Pointing that user at the sync log
                // sends them hunting for an outage that never happened.
                bool bundleLanded = File.Exists(GameDataPaths.TextMapJson(game, "EN"));

                result.FailureReason = bundleLanded
                    ? $"{game} only has English source text — its dialogue ids are minted at build " +
                      $"time and no {inputLang.ToUpperInvariant()} version exists. Set the source " +
                      "language to English in Settings."
                    : $"TextMap{inputLang.ToUpperInvariant()}.json for {game} ships inside the gamedata " +
                      "bundle, and no bundle was installed. Check the gamedata sync log lines above " +
                      "(no bundle published for this game, offline, or tier-gated).";
                if (!bundleLanded) result.PackStatus = bundleStatus;
                Logger.Log.Warn($"Bootstrap: {result.FailureReason}");
                return result;
            }

            progress?.Report((100, "Language data ready."));
            result.Ready = true;
            return result;
        }
    }
}
