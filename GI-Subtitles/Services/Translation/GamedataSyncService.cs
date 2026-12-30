using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Security;

namespace GI_Subtitles.Services.Translation
{
    public sealed class GamedataSyncResult
    {
        public bool Downloaded { get; internal set; }
        public bool UpToDate { get; internal set; }
        public bool Skipped { get; internal set; }
        public bool Failed { get; internal set; }
        /// <summary>
        /// Report a failure to the player when only this bundle can supply the game's text.
        /// </summary>
        public DictionarySyncStatus Status { get; internal set; }
        public long MissingBytes { get; internal set; }
        public string Message { get; internal set; }
    }

    // Install prediction data off the UI thread from the release paired with the translation pack.
    // ZZZ's upstream keys are strings. Only the same bundle's English map can resolve its generated numeric IDs.
    public sealed class GamedataSyncService
    {
        private static string ManifestPath => Path.Combine(GameDataPaths.Root, "gamedata-manifest.json");
        private static readonly object _manifestLock = new object();

        private readonly KaptionApiClient _api;
        private readonly LicenseService _license;
        private readonly FileProtectionHelper _protector;

        public GamedataSyncService(
            KaptionApiClient api,
            LicenseService license,
            IFileProtectionService protector)
        {
            _api = api ?? throw new ArgumentNullException(nameof(api));
            _license = license ?? throw new ArgumentNullException(nameof(license));
            if (protector == null) throw new ArgumentNullException(nameof(protector));
            _protector = new FileProtectionHelper(protector);
        }

        /// <summary>
        /// Share one sync per game across startup and load. A different pack, cancelled pass or outstanding repair
        /// requires a separate attempt after the current one finishes.
        /// </summary>
        public async Task<GamedataSyncResult> SyncAsync(
            string game, CancellationToken ct, string pairFileVersionId = null,
            bool showProgress = false, FileRepair repair = FileRepair.None)
        {
            var mine = new Pass(pairFileVersionId) { ShowProgress = showProgress };
            while (true)
            {
                var running = Running.GetOrAdd(game ?? "", mine);
                if (running == mine) break;
                if (showProgress) running.ShowProgress = true;
                GamedataSyncResult other;
                try { other = await running.Answer.Task.WaitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    return new GamedataSyncResult { Failed = true, Status = DictionarySyncStatus.Failed, Message = "Cancelled." };
                }
                if (other == null || running.Pair != pairFileVersionId) continue;
                if (repair != FileRepair.None)
                {
                    if (other.Downloaded) return other;
                    continue;
                }
                // Only the original caller reports new files.
                // Counting twice would prompt an unnecessary restart.
                return other.Downloaded ? new GamedataSyncResult { UpToDate = true } : other;
            }

            GamedataSyncResult answer = null;
            try
            {
                var done = await SyncOnceAsync(game, ct, pairFileVersionId, mine, repair).ConfigureAwait(false);
                if (done.Downloaded || done.UpToDate || !ct.IsCancellationRequested) answer = done;
                return done;
            }
            finally
            {
                Running.TryRemove(game ?? "", out _);
                mine.Answer.TrySetResult(answer);
            }
        }

        private static readonly ConcurrentDictionary<string, Pass> Running = new(StringComparer.OrdinalIgnoreCase);

        private sealed class Pass(string pair)
        {
            private volatile bool _showProgress;
            public string Pair { get; } = pair;
            /// <summary>
            /// A later caller waiting on the same download can enable progress.
            /// </summary>
            public bool ShowProgress { get => _showProgress; set => _showProgress = value; }
            public TaskCompletionSource<GamedataSyncResult> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class PassProgress(Pass pass, IProgress<double> shown) : IProgress<double>
        {
            public void Report(double value) { if (pass.ShowProgress) shown.Report(value); }
        }

        private async Task<GamedataSyncResult> SyncOnceAsync(
            string game, CancellationToken ct, string pairFileVersionId, Pass pass, FileRepair repair)
        {
            var result = new GamedataSyncResult();
            var watch = Stopwatch.StartNew();

            if (string.IsNullOrWhiteSpace(game))
            {
                result.Skipped = true;
                result.Message = "GamedataSync: skipped — game not configured.";
                Logger.Log.Info(result.Message);
                return result;
            }

            if (repair != FileRepair.None) MarkForRepair(game, repair, ManifestPath);

            var session = _license.CurrentActivation;
            if (session == null || string.IsNullOrEmpty(session.DeviceSessionJwt))
            {
                result.Skipped = true;
                result.Status = DictionarySyncStatus.NotSignedIn;
                result.Message = "GamedataSync: skipped — no active license session.";
                Logger.Log.Info(result.Message);
                return result;
            }

            byte[] distKey = session.DistributionKey;
            if (distKey == null || distKey.Length != 32)
            {
                result.Failed = true;
                result.Status = DictionarySyncStatus.KeyMissing;
                result.Message = "GamedataSync: distribution key missing — re-activate to refresh.";
                Logger.Log.Warn(result.Message);
                return result;
            }

            IReadOnlyList<GamedataMetadata> remoteBundles;
            try
            {
                if (!string.IsNullOrEmpty(pairFileVersionId))
                    Logger.Log.Info($"GamedataSync: requesting the bundle paired with pack {pairFileVersionId}.");
                remoteBundles = await _api.GetGamedataAsync(session.DeviceSessionJwt, game, ct, pairFileVersionId)
                    .ConfigureAwait(false);
            }
            catch (UnauthorizedException ex)
            {
                Logger.Log.Warn($"GamedataSync: listing returned 401 — {ex.Message}");
                try { _license?.ReportRemoteRevocation($"GamedataSync 401: {ex.Message}", session.DeviceSessionJwt); } catch { }
                result.Failed = true;
                result.Status = DictionarySyncStatus.NotSignedIn;
                result.Message = "Please sign in again.";
                return result;
            }
            catch (ForbiddenException ex)
            {
                // Lack of bundle access still permits a local graph build where supported.
                Logger.Log.Info($"GamedataSync: /gamedata returned 403 — tier-gated. {ex.Message}");
                result.Skipped = true;
                result.Status = DictionarySyncStatus.NothingListed;
                result.Message = "No gamedata bundle on your current plan — using runtime build.";
                return result;
            }
            catch (ApiUnavailableException ex)
            {
                // A cached bundle or local build can keep prediction working during an outage.
                Logger.Log.Info($"GamedataSync: offline ({ex.Message}) — using cached bundle.");
                result.Skipped = true;
                result.Status = DictionarySyncStatus.Offline;
                result.Message = "Offline.";
                return result;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"GamedataSync: unexpected listing failure: {ex.Message}");
                result.Failed = true;
                result.Status = DictionarySyncStatus.Failed;
                result.Message = ex.Message;
                return result;
            }

            var latest = remoteBundles
                .Where(b => string.Equals(b.Game, game, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(b => b.ReleasedAt)
                .FirstOrDefault();
            if (latest == null)
            {
                // An unpublished bundle is an expected condition.
                result.Skipped = true;
                result.Status = DictionarySyncStatus.NothingListed;
                result.Message = $"No gamedata bundle available for {game} yet — using runtime build.";
                Logger.Log.Info($"GamedataSync: no bundle on R2 for {game}; falling back to DialogGraphDownloader.");
                return result;
            }

            var manifest = LoadManifest();
            string key = ManifestKey(game);
            // Server upserts can preserve the ID. The encrypted SHA-256 changes with each fresh IV, so it detects republication.
            // Download once when older manifests lack the digest.
            if (repair != FileRepair.None && manifest.TryGetValue(key, out var broken) && broken != null)
                Mark(broken, repair);   // a full disk may have kept the first save out
            bool shaMatches = manifest.TryGetValue(key, out var existing)
                && !string.IsNullOrEmpty(existing.FileSha256)
                && string.Equals(existing.FileSha256, latest.Sha256, StringComparison.OrdinalIgnoreCase);

            if (existing != null
                && string.Equals(existing.Version, latest.Version, StringComparison.Ordinal)
                && shaMatches
                && !existing.Refetch
                && LocalBundleIsComplete(game, existing.TextMapEnFromBundle))
            {
                Logger.Log.Info(
                    $"GamedataSync: up-to-date — {game} v{latest.Version} " +
                    $"already installed (downloaded {FormatRelative(existing.DownloadedAtUnix)}, sha matches).");
                result.UpToDate = true;
                return result;
            }

            // The download client removes KAPD encryption in place,
            // leaving a temporary plaintext bundle.
            GameDataPaths.EnsureGameDir(game);
            string tmpBundle = Path.Combine(GameDataPaths.GameDir(game), "gamedata-bundle.tmp");
            TryDelete(tmpBundle);

            Logger.Log.Info(
                $"GamedataSync: downloading {game} v{latest.Version} " +
                $"({latest.Size:N0} bytes, id={latest.GamedataVersionId})");
            var dlWatch = Stopwatch.StartNew();
            if (pass.ShowProgress) DictionarySyncService.PublishProgress(new DictionarySyncService.DownloadProgressInfo(game, "EN", 0, latest.Size));
            try
            {
                SafeFile.RequireRoom(GameDataPaths.GameDir(game), 2 * latest.Size);
                await _api.DownloadGamedataAsync(
                    session.DeviceSessionJwt,
                    latest,
                    tmpBundle,
                    progress: new PassProgress(pass, new DictionarySyncService.PackProgress(game, "EN", latest.Size)),
                    ct: ct,
                    distributionKey: distKey).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // A game switch or shutdown can cancel the request normally.
                Logger.Log.Info("GamedataSync: download cancelled.");
                TryDelete(tmpBundle);
                result.Failed = true;
                result.Status = DictionarySyncStatus.Failed;
                result.Message = "Cancelled.";
                return result;
            }
            catch (ApiUnavailableException ex)
            {
                // Retry interrupted transfers on the next sync (KAPTION-DESKTOP-3).
                Logger.Log.Warn($"GamedataSync: download failed on the network: {ex.Message}");
                TryDelete(tmpBundle);
                result.Failed = true;
                result.Status = DictionarySyncStatus.Failed;
                result.Message = ex.Message;
                return result;
            }
            catch (UnauthorizedException ex)
            {
                Logger.Log.Warn($"GamedataSync: download returned 401 — {ex.Message}");
                try { _license?.ReportRemoteRevocation($"GamedataSync 401: {ex.Message}", session.DeviceSessionJwt); } catch { }
                TryDelete(tmpBundle);
                result.Failed = true;
                result.Status = DictionarySyncStatus.NotSignedIn;
                result.Message = "Please sign in again.";
                return result;
            }
            catch (Exception ex)
            {
                TryDelete(tmpBundle);
                result.Failed = true;
                result.Status = DictionarySyncStatus.Failed;
                result.Message = ex.Message;
                if (SafeFile.IsDiskFull(ex))
                {
                    result.Status = DictionarySyncStatus.DiskFull;
                    result.MissingBytes = SafeFile.MissingOr(ex, GameDataPaths.GameDir(game), 2 * latest.Size, latest.Size);
                    Logger.Log.Warn($"GamedataSync: no room for the {game} bundle: {result.MissingBytes:N0} bytes more needed.");
                }
                else if (DictionarySyncService.IsRateLimit(ex) || SafeFile.IsHeld(ex))
                    Logger.Log.Warn($"GamedataSync: download failed, the next sync tries again: {ex.Message}");
                else Logger.Log.Error($"GamedataSync: download failed: {ex.Message}", ex);
                return result;
            }
            finally
            {
                if (pass.ShowProgress) DictionarySyncService.PublishProgress(null);
            }
            dlWatch.Stop();

            long bundleBytes = File.Exists(tmpBundle) ? new FileInfo(tmpBundle).Length : 0;
            double mbPerSec = dlWatch.ElapsedMilliseconds > 0 && bundleBytes > 0
                ? (bundleBytes / 1_048_576.0) / (dlWatch.ElapsedMilliseconds / 1000.0)
                : 0;
            Logger.Log.Info(
                $"GamedataSync: fetched {bundleBytes:N0} plaintext bytes in " +
                $"{dlWatch.ElapsedMilliseconds} ms ({mbPerSec:0.#} MB/s). Splitting bundle...");

            // Always remove the decrypted bundle, even if splitting fails.
            // Leaving it would defeat local file protection.
            BundleInstallResult install;
            try
            {
                install = InstallBundleFromFile(tmpBundle, game, _protector);
            }
            finally
            {
                TryDelete(tmpBundle);
            }

            if (!install.Success)
            {
                result.Failed = true;
                result.Message = install.Message;
                result.Status = install.DiskFull ? DictionarySyncStatus.DiskFull : DictionarySyncStatus.Failed;
                if (install.DiskFull)
                    result.MissingBytes = SafeFile.MissingOr(null, GameDataPaths.GameDir(game), 2 * latest.Size, latest.Size);
                return result;
            }

            long splitMs = install.SplitMs;
            bool textMapEnInstalled = install.TextMapEnInstalled;

            manifest[key] = new GamedataManifestEntry
            {
                Game = game,
                Version = latest.Version,
                GamedataVersionId = latest.GamedataVersionId,
                FileSha256 = latest.Sha256,
                DownloadedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                FileSizeBytes = latest.Size,
                TextMapEnFromBundle = textMapEnInstalled,
                RepairedSha256 = existing?.RepairedSha256,
            };
            SaveManifest(manifest);

            watch.Stop();
            Logger.Log.Info(
                $"GamedataSync: installed {game} v{latest.Version} — " +
                $"split in {splitMs} ms, total {watch.ElapsedMilliseconds} ms" +
                (textMapEnInstalled ? ", TextMapEN.json written from bundle." : ".") +
                (install.CharactersInstalled ? " Character data updated." : ""));
            if (install.CharactersInstalled)
                GI_Subtitles.Services.Characters.CharacterCatalogService.Invalidate(game);

            result.Downloaded = true;
            return result;
        }

        // For bundle-supplied TextMapEN.json, disable every upstream mirror to prevent competing writers.
        // The dialogue loader opens this map directly as plaintext.
        internal const string TextMapEnSection = "textmap_en";

        internal sealed class BundleInstallResult
        {
            public bool Success { get; internal set; }
            public string Message { get; internal set; }
            public bool DiskFull { get; internal set; }
            public long SplitMs { get; internal set; }
            public bool TextMapEnInstalled { get; internal set; }
            public bool CharactersInstalled { get; internal set; }
        }

        // Reject invalid bundles before writing anything into the game folder.
        internal static BundleInstallResult InstallBundleFromFile(
            string bundlePath, string game, FileProtectionHelper protector)
        {
            if (protector == null) throw new ArgumentNullException(nameof(protector));
            var outcome = new BundleInstallResult();

            GameDataPaths.EnsureGameDir(game);

            // textmap_en arrives before extension.game.
            // Stage it until we know the bundle belongs to this game.
            string stagedTextMapEn = Path.Combine(
                GameDataPaths.GameDir(game), "TextMapEN.json.bundle.tmp");
            TryDelete(stagedTextMapEn);

            try
            {
                JsonObject bundle;
                try
                {
                    bundle = ReadBundleStagingTextMap(bundlePath, stagedTextMapEn, out bool hasTextMapEn);
                    if (!hasTextMapEn) stagedTextMapEn = null;
                }
                catch (Exception ex)
                {
                    outcome.DiskFull = SafeFile.IsDiskFull(ex);
                    if (outcome.DiskFull) Logger.Log.Warn($"GamedataSync: the disk filled up while unpacking: {ex.Message}");
                    else Logger.Log.Error($"GamedataSync: bundle parse failed: {ex.Message}");
                    outcome.Message = "Bundle parse failed — the download may be corrupt. Please retry.";
                    return outcome;
                }

                var bundleVersion = ReadInt(bundle["bundle_version"]);
                // V1 has no extension. V2 adds game identity, a
                // BundleMeta sidecar and an optional English map.
                if (bundleVersion != 1 && bundleVersion != 2)
                {
                    Logger.Log.Warn($"GamedataSync: unknown bundle_version={bundleVersion}; refusing to install.");
                    outcome.Message = "Bundle format is newer than this Kaption build supports. Update the app.";
                    return outcome;
                }

                // A declared game mismatch means the wrong R2 object.
                // Never mix files across games.
                string bundleGame = bundle["extension"]?["game"]?.ToString();
                if (bundleVersion >= 2 && !string.IsNullOrEmpty(bundleGame) &&
                    !string.Equals(bundleGame, game, StringComparison.OrdinalIgnoreCase))
                {
                    Logger.Log.Error(
                        $"GamedataSync: bundle declares game=\"{bundleGame}\" but we " +
                        $"requested game=\"{game}\". Refusing to install.");
                    outcome.Message = "Bundle is for a different game than requested. Please retry.";
                    return outcome;
                }

                // All five indexes are required.
                // V1, Genshin and Star Rail bundles can legitimately omit textmap_en.
                var expectedSections = new (string bundleKey, string jsonPath)[]
                {
                    ("dialog_graph",    GameDataPaths.DialogGraphJson(game)),
                    ("hash_to_dialogs", GameDataPaths.HashToDialogsJson(game)),
                    ("npc_names",       GameDataPaths.NpcNamesJson(game)),
                    ("talk_index",      GameDataPaths.TalkIndexJson(game)),
                    ("quest_info",      GameDataPaths.QuestInfoJson(game)),
                };
                foreach (var (k, _) in expectedSections)
                {
                    if (bundle[k] == null)
                    {
                        Logger.Log.Error($"GamedataSync: bundle missing required section '{k}'.");
                        outcome.Message = $"Bundle is missing '{k}'. Retry or contact support.";
                        return outcome;
                    }
                }

                var splitWatch = Stopwatch.StartNew();
                try
                {
                    foreach (var (k, jsonPath) in expectedSections)
                    {
                        // Protect each section and remove its plaintext sibling so the
                        // loader sees the same format as a local build.
                        protector.SaveProtectedJson(jsonPath, bundle[k]);
                    }

                    // Persist bundle_version and extension.game so the
                    // loader can recheck game identity.
                    if (bundleVersion >= 2)
                    {
                        var meta = new JsonObject
                        {
                            ["bundle_version"] = bundleVersion,
                            ["extension"] = new JsonObject
                            {
                                ["game"] = string.IsNullOrEmpty(bundleGame) ? game : bundleGame,
                            },
                        };
                        protector.SaveProtectedJson(GameDataPaths.BundleMetaJson(game), meta);
                    }

                    // Character data is optional. Its absence must not disable dialogue.
                    if (bundle["characters"] is JsonObject characters)
                    {
                        try
                        {
                            protector.SaveProtectedJson(GameDataPaths.CharactersJson(game), characters);
                            outcome.CharactersInstalled = true;
                        }
                        catch (Exception ex)
                        {
                            Logger.Log.Warn($"GamedataSync: characters section not written: {ex.Message}");
                        }
                    }

                    // Commit the English map last so it never points to an old graph. A failed map write must block the manifest
                    // update or the next sync could skip a bundle whose hashes cannot resolve.
                    if (stagedTextMapEn != null)
                    {
                        bool committed = CommitStagedTextMapEn(game, stagedTextMapEn);
                        stagedTextMapEn = null; // ownership moved; don't delete in finally
                        if (!committed)
                        {
                            outcome.Message =
                                "Could not write TextMapEN.json from the bundle. Retry, or free up " +
                                "disk space if that's the problem.";
                            return outcome;
                        }
                        outcome.TextMapEnInstalled = true;
                    }
                }
                catch (Exception ex)
                {
                    outcome.DiskFull = SafeFile.IsDiskFull(ex);
                    if (outcome.DiskFull || SafeFile.IsHeld(ex)) Logger.Log.Warn($"GamedataSync: section not written, the next sync tries again: {ex.Message}");
                    else Logger.Log.Error($"GamedataSync: section write failed: {ex.Message}");
                    outcome.Message = ex.Message;
                    return outcome;
                }
                splitWatch.Stop();

                outcome.SplitMs = splitWatch.ElapsedMilliseconds;
                outcome.Success = true;
                return outcome;
            }
            finally
            {
                if (stagedTextMapEn != null) TryDelete(stagedTextMapEn);
            }
        }

        // Copy the minified 22 MB ZZZ map directly to staging.
        // Materializing it as JSON nodes costs about 100 MB extra.
        private static JsonObject ReadBundleStagingTextMap(
            string bundlePath, string stagePath, out bool hasTextMapEn)
        {
            hasTextMapEn = false;
            var bundle = new JsonObject();

            // Memory-map the bundle to avoid large startup
            // allocations (58 MB for ZZZ, 26 MB for Genshin).
            var fileInfo = new FileInfo(bundlePath);
            if (fileInfo.Length == 0)
                throw new JsonException($"Bundle '{bundlePath}' is empty.");
            if (fileInfo.Length > int.MaxValue)
                throw new JsonException($"Bundle '{bundlePath}' exceeds the 2 GB span limit.");

            using (var mmf = MemoryMappedFile.CreateFromFile(
                       bundlePath, FileMode.Open, null, 0, MemoryMappedFileAccess.Read))
            using (var view = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
            {
                unsafe
                {
                    byte* basePtr = null;
                    view.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
                    try
                    {
                        int length = (int)fileInfo.Length;
                        var utf8 = new ReadOnlySpan<byte>(basePtr, length);
                        int origin = length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF ? 3 : 0;

                        var reader = new Utf8JsonReader(utf8.Slice(origin), new JsonReaderOptions
                        {
                            CommentHandling = JsonCommentHandling.Skip,
                            AllowTrailingCommas = true,
                        });

                        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                            throw new JsonException("Bundle root is not a JSON object.");

                        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                        {
                            string name = reader.GetString();
                            if (!reader.Read())
                                throw new JsonException($"Bundle truncated after property '{name}'.");

                            if (string.Equals(name, TextMapEnSection, StringComparison.Ordinal))
                            {
                                long valueStart = reader.TokenStartIndex;
                                reader.Skip();
                                long valueEnd = reader.BytesConsumed;

                                Directory.CreateDirectory(Path.GetDirectoryName(stagePath));
                                using (var fs = new FileStream(
                                           stagePath, FileMode.Create, FileAccess.Write, FileShare.None))
                                {
                                    var section = utf8.Slice(
                                        origin + (int)valueStart, (int)(valueEnd - valueStart));
                                    fs.Write(section);
                                    fs.Flush(flushToDisk: true);
                                }
                                hasTextMapEn = true;
                            }
                            else
                            {
                                bundle[name] = JsonNode.Parse(ref reader);
                            }
                        }
                    }
                    finally
                    {
                        view.SafeMemoryMappedViewHandle.ReleasePointer();
                    }
                }
            }

            return bundle;
        }

        private static int ReadInt(JsonNode node)
        {
            if (node is JsonValue value)
            {
                if (value.TryGetValue(out int asInt)) return asInt;
                if (value.TryGetValue(out string asString) &&
                    int.TryParse(asString, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                {
                    return parsed;
                }
            }
            return 0;
        }

        private static bool CommitStagedTextMapEn(string game, string stagePath)
        {
            string finalPath = GameDataPaths.TextMapJson(game, "EN");
            try
            {
                SafeFile.Replace(stagePath, finalPath);

                // The old mirror ETag describes different content
                // and could suppress a future fetch.
                TryDelete(GameDataPaths.TextMapMetaJson(game, "EN"));

                // Merged dictionaries and matcher indexes depend on the previous English map.
                int invalidated = GameDataUpdateService.InvalidateDownstreamCaches(
                    GameDataPaths.GameDir(game), "EN");

                long bytes = new FileInfo(finalPath).Length;
                Logger.Log.Info(
                    $"GamedataSync: wrote {Path.GetFileName(finalPath)} from bundle section " +
                    $"'{TextMapEnSection}' ({bytes:N0} bytes); invalidated {invalidated} cache file(s).");
                return true;
            }
            catch (Exception ex)
            {
                string message = $"GamedataSync: could not commit {TextMapEnSection} to {finalPath}: {ex.Message}";
                if (SafeFile.IsHeld(ex) || SafeFile.IsDiskFull(ex)) Logger.Log.Warn(message);
                else Logger.Log.Error(message);
                TryDelete(stagePath);
                return false;
            }
        }

        // A current manifest does not prove the files still exist.
        // Require the English map too when the bundle supplied it.
        private bool LocalBundleIsComplete(string game, bool expectTextMapEn)
        {
            if (expectTextMapEn && !File.Exists(GameDataPaths.TextMapJson(game, "EN")))
                return false;

            return _protector.FileExists(GameDataPaths.DialogGraphJson(game))
                && _protector.FileExists(GameDataPaths.HashToDialogsJson(game))
                && _protector.FileExists(GameDataPaths.NpcNamesJson(game))
                && _protector.FileExists(GameDataPaths.TalkIndexJson(game))
                && _protector.FileExists(GameDataPaths.QuestInfoJson(game));
        }

        // Keep installed files in place pending repair.
        internal static bool MarkForRepair(string game, FileRepair repair, string manifestPath)
        {
            if (string.IsNullOrWhiteSpace(game))
                return false;

            lock (_manifestLock)
            {
                var manifest = LoadManifest(manifestPath);
                if (!manifest.TryGetValue(ManifestKey(game), out var row) || row == null)
                    return false;
                Mark(row, repair);
                SaveManifest(manifest, manifestPath);
            }
            return true;
        }

        private static void Mark(GamedataManifestEntry row, FileRepair repair)
        {
            row.Refetch = true;
            if (repair == FileRepair.Damaged) row.RepairedSha256 = row.FileSha256;
        }

        // Allow one repeat download per damaged publication.
        internal static bool MayRepairDamage(string game) =>
            !LoadManifest().TryGetValue(ManifestKey(game), out var row) || row == null || row.Refetch
            || string.IsNullOrEmpty(row.RepairedSha256) || !string.Equals(row.RepairedSha256, row.FileSha256, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The protected set excludes plaintext TextMapEN and optional character data.
        /// </summary>
        public static IReadOnlyList<string> MachineBoundDialogueFiles(string game) => new[]
        {
            GameDataPaths.DialogGraphJson(game),
            GameDataPaths.HashToDialogsJson(game),
            GameDataPaths.NpcNamesJson(game),
            GameDataPaths.TalkIndexJson(game),
            GameDataPaths.QuestInfoJson(game),
            GameDataPaths.BundleMetaJson(game),
        };

        private static string ManifestKey(string game) => $"gamedata/{game.ToLowerInvariant()}";

        private static Dictionary<string, GamedataManifestEntry> LoadManifest() => LoadManifest(ManifestPath);

        private static Dictionary<string, GamedataManifestEntry> LoadManifest(string manifestPath)
        {
            lock (_manifestLock)
            {
                if (!File.Exists(manifestPath))
                    return new Dictionary<string, GamedataManifestEntry>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    string json = File.ReadAllText(manifestPath);
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, GamedataManifestEntry>>(json, JsonDefaults.Options);
                    return loaded ?? new Dictionary<string, GamedataManifestEntry>(StringComparer.OrdinalIgnoreCase);
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"GamedataSync: manifest load failed ({ex.Message}); starting fresh.");
                    return new Dictionary<string, GamedataManifestEntry>(StringComparer.OrdinalIgnoreCase);
                }
            }
        }

        private static void SaveManifest(Dictionary<string, GamedataManifestEntry> manifest)
            => SaveManifest(manifest, ManifestPath);

        private static void SaveManifest(Dictionary<string, GamedataManifestEntry> manifest, string manifestPath)
        {
            lock (_manifestLock)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(manifestPath));
                    SafeFile.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, JsonDefaults.Indented));
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"GamedataSync: manifest save failed: {ex.Message}");
                }
            }
        }

        private static string FormatRelative(long unixSeconds)
        {
            if (unixSeconds <= 0) return "at unknown time";
            var then = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
            var age = DateTimeOffset.UtcNow - then;
            if (age.TotalSeconds < 60) return "just now";
            if (age.TotalMinutes < 60) return $"{(int)age.TotalMinutes} min ago";
            if (age.TotalHours < 24) return $"{(int)age.TotalHours} h ago";
            if (age.TotalDays < 30) return $"{(int)age.TotalDays} d ago";
            return then.ToLocalTime().ToString("yyyy-MM-dd");
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException ex) { Logger.Log.Warn($"GamedataSync: could not delete {path}: {ex.Message}"); }
            catch (UnauthorizedAccessException ex) { Logger.Log.Warn($"GamedataSync: access denied deleting {path}: {ex.Message}"); }
        }

        /// <summary>Keep gamedata and pack manifest schemas independent.</summary>
        public sealed class GamedataManifestEntry
        {
            public string Game { get; set; }
            public string Version { get; set; }
            public string GamedataVersionId { get; set; }
            public string FileSha256 { get; set; }
            public long DownloadedAtUnix { get; set; }
            public long FileSizeBytes { get; set; }

            /// <summary>
            /// A missing flag means the upstream mirror supplies the English map.
            /// </summary>
            public bool TextMapEnFromBundle { get; set; }
            /// <summary>Unreadable files override a matching version.</summary>
            public bool Refetch { get; set; }
            /// <summary>Track the digest already retried for damage.</summary>
            public string RepairedSha256 { get; set; }
        }
    }
}
