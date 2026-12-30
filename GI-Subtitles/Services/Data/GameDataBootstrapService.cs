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
    public sealed class GameDataBootstrapResult
    {
        public bool Ready { get; internal set; }

        public bool InputDownloaded { get; internal set; }

        public bool OutputDownloaded { get; internal set; }

        public bool GraphDownloaded { get; internal set; }

        public string FailureReason { get; internal set; }

        public DictionarySyncStatus? PackStatus { get; internal set; }

        public long MissingBytes { get; internal set; }
    }

    /// <summary>
    /// Prepare the local files needed to build the matcher.
    /// Repeated calls can reuse current data.
    /// </summary>
    public sealed class GameDataBootstrapService
    {
        private static readonly TimeSpan StepBudget = TimeSpan.FromMinutes(10);

        private static CancellationTokenSource Budget(CancellationToken ct)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(StepBudget);
            return cts;
        }

        internal static (DictionarySyncStatus Status, long Missing) WhyMirrorFailed(Exception ex, string dir) =>
            // The mirrors list no size: Genshin's text is the largest at about 70 MB.
            SafeFile.IsDiskFull(ex) ? (DictionarySyncStatus.DiskFull, SafeFile.MissingOr(ex, dir, 70L << 20, 70L << 20))
                // A server error needs different instructions from a lost connection.
                : SafeFile.Any(ex, e => e is System.Net.Http.HttpRequestException { StatusCode: null } or ApiUnavailableException
                    or System.Net.Http.HttpIOException or System.Net.Sockets.SocketException) ? (DictionarySyncStatus.Offline, 0)
                : (DictionarySyncStatus.Failed, 0);

        private static void FailedOn(GameDataBootstrapResult result, Exception ex, string game) =>
            (result.PackStatus, result.MissingBytes) = WhyMirrorFailed(ex, GameDataPaths.GameDir(game));

        private static void LogThrown(GameDataBootstrapResult result, Exception ex, string message)
        {
            // A 404 may mean a moved file.
            // Busy hosts and timeouts usually recover on their own.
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

            // Required R2 downloads use a 30-second stall limit so slow transfers can finish (KAPTION-DESKTOP-6).
            // Mirrors get ten minutes. Optional work has a separate ten minutes from its first step.
            using var mirrorCts = Budget(ct);
            using var optionalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bool optionalStarted = false;
            CancellationToken Optional()
            {
                if (!optionalStarted) { optionalStarted = true; optionalCts.CancelAfter(StepBudget); }
                return optionalCts.Token;
            }

            // Use one writer per TextMap. ZZZ IDs come from the bundle builder,
            // so check unmirrored input after bundle sync.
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

            // Public mirrors supply languages such as German.
            // Only DictionarySync supplies Polish.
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
                            // Report sync status so players can tell a missing
                            // release from a failed download or sign-in.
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
                if (Logger.IsDebugEnabled)
                {
                    Logger.Log.Debug($"Bootstrap: output TextMap{outputLang.ToUpperInvariant()} already present; opportunistic refresh.");
                }
                try
                {
                    // A slow refresh must not block startup when the cached pack works.
                    if (mirrored)
                    {
                        var updater = new GameDataUpdateService();
                        await updater.CheckAndUpdateAsync(game, inputLang, outputLang, Optional()).ConfigureAwait(false);
                    }
                    else if (!DictionarySyncService.JustChecked(game, outputLang))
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
                    Logger.Log.Warn($"Bootstrap: opportunistic refresh failed (non-fatal): {ex.Message}");
                }
            }

            // If the bundle leaves prediction files missing,
            // DialogGraphDownloader can build the same files locally.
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
                // The bundle is required only when it supplies a
                // missing input map with no public mirror.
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
                Logger.Log.Warn($"Bootstrap: gamedata sync threw (non-fatal): {ex.Message}");
            }

            // A missing source map would leave the matcher
            // unable to resolve any dialogue hashes.
            if (!inputMirrored && !File.Exists(GameDataPaths.TextMapJson(game, inputLang)))
            {
                // Bundle IDs are built from English alone.
                // If English is present, another missing source language is unsupported.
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
