using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Security;

namespace GI_Subtitles.Services.Translation
{
    internal enum SetupPackState { Missing, Unconfirmed, Installed }

    public enum DictionarySyncStatus
    {
        Ok,
        NotConfigured,
        NotSignedIn,
        KeyMissing,
        Offline,
        NothingListed,
        Failed,
        DiskFull,
    }

    /// <summary>
    /// Keep diagnostics in English and show players localized status messages.
    /// </summary>
    public static class DictionarySyncNotice
    {
        /// <summary>
        /// Preserve a failed download message across the next
        /// inventory scan when no pack was installed.
        /// </summary>
        public static (string Key, string Fallback)? ForBanner(DictionarySyncStatus? download, DictionarySyncStatus scan, bool hasPack = true) =>
            (download is { } d ? For(d, hasPack) : null) ?? For(scan, hasPack);

        /// <summary>Only promise offline subtitles if a pack is installed.</summary>
        public static (string Key, string Fallback)? For(DictionarySyncStatus status, bool hasPack = true) => status switch
        {
            DictionarySyncStatus.Offline when !hasPack => ("shell_Card_Offline_NoPack", "I need the internet to download the subtitles."),
            DictionarySyncStatus.NotConfigured => ("Sync_Status_NotConfigured", "Pick a game and a language first, then try again."),
            DictionarySyncStatus.NotSignedIn => ("Sync_Status_NotSignedIn", "Sign in to your Kaption account to download translation packs."),
            DictionarySyncStatus.KeyMissing => ("Sync_Status_KeyMissing", "Your sign-in needs a refresh. Sign out, sign in again and retry."),
            DictionarySyncStatus.Offline => ("Sync_Status_Offline", "Can't reach Kaption right now. The packs you already have still work."),
            DictionarySyncStatus.NothingListed => ("Sync_Status_NothingListed", "No translation pack is out for this game and language yet. It will download on its own once it's ready."),
            DictionarySyncStatus.Failed => ("Sync_Status_Failed", "The download didn't finish. Try again in a moment."),
            DictionarySyncStatus.DiskFull => ("Sync_Status_DiskFull", "Not enough space on the disk. Free up {0} MB more, then try again."),
            _ => null,
        };

        /// <summary>Show missing space in MB, rounded up to at least one.</summary>
        public static string Fill(string line, long missingBytes) =>
            line.Replace("{0}", Math.Max(1, (long)Math.Ceiling(missingBytes / 1048576.0)).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public enum FileRepair
    {
        None,
        OtherKey,
        /// <summary>
        /// Retry damage once per published file and record the attempt in the manifest.
        /// </summary>
        Damaged,
    }

    public sealed class DictionarySyncResult
    {
        public DictionarySyncStatus Status { get; internal set; }
        public int Downloaded { get; internal set; }
        public int UpToDate { get; internal set; }
        /// <summary>
        /// Identical content only needs a new version label. No rebuild or restart is required.
        /// </summary>
        public int Relabelled { get; internal set; }
        public int Skipped { get; internal set; }
        public int Failed { get; internal set; }
        public long MissingBytes { get; internal set; }
        public List<string> Messages { get; } = new List<string>();
        /// <summary>
        /// Version notices cover existing installations, including
        /// relabels, and exclude first installs.
        /// </summary>
        public List<Notices.PackVersionChange> VersionChanges { get; } = new List<Notices.PackVersionChange>();

        public bool Ok => Failed == 0;

        // If every listed pack was skipped, the player still needs to know why nothing arrived.
        internal void SettleAfterDownloads()
        {
            if (Status == DictionarySyncStatus.Ok && Skipped > 0 && Downloaded + UpToDate + Relabelled == 0)
                Status = DictionarySyncStatus.NothingListed;
        }
    }

    // Run sync off the UI thread. Replace distribution encryption with machine-bound protection before updating
    // the manifest and remove the temporary plaintext even if installation fails.
    public sealed class DictionarySyncService
    {
        private static string ManifestPath => GameDataPaths.ManifestFile;

        public static DownloadProgressInfo CurrentDownload { get; private set; }

        /// <summary>Raised on a pool thread about every percent of a pack download, and once with null when it ends.</summary>
        public static event Action<DownloadProgressInfo> DownloadProgress;

        public sealed record DownloadProgressInfo(string Game, string Language, double Fraction, long TotalBytes);

        internal static void PublishProgress(DownloadProgressInfo info)
        {
            CurrentDownload = info;
            try { DownloadProgress?.Invoke(info); }
            catch (Exception ex) { Logger.Log.Warn($"DictionarySync: progress listener threw: {ex.Message}"); }
        }

        // Report whole percentages synchronously to avoid posting every chunk to the UI.
        internal sealed class PackProgress : IProgress<double>
        {
            private readonly string _game, _language;
            private readonly long _total;
            private int _lastPercent = -1;

            public PackProgress(string game, string language, long total) { _game = game; _language = language; _total = total; }

            public void Report(double value)
            {
                int percent = (int)Math.Clamp(value * 100, 0, 100);
                if (percent == _lastPercent) return;
                _lastPercent = percent;
                PublishProgress(new DownloadProgressInfo(_game, _language, Math.Clamp(value, 0, 1), _total));
            }
        }

        public static IReadOnlyDictionary<string, ManifestEntry> GetManifestSnapshot()
        {
            return LoadManifest();
        }

        /// <summary>
        /// Send the installed FileVersionId as pair so the bundle matches the pack.
        /// </summary>
        public static string GetInstalledFileVersionId(string game, string language)
            => FindFileVersionId(LoadManifest(), game, language);

        public static string GetInstalledVersion(string game, string language) =>
            CheckInstalledPack(game, language) != SetupPackState.Missing
            && LoadManifest().TryGetValue(ManifestKey(game, language), out var entry) ? entry?.Version : null;

        // Check the actual pack because the pairing record can outlive a removed file.
        internal static SetupPackState CheckInstalledPack(string game, string language)
        {
            var manifest = LoadManifest();
            if (FindFileVersionId(manifest, game, language) == null) return SetupPackState.Missing;
            if (manifest[ManifestKey(game, language)].Refetch) return SetupPackState.Missing;
            string path = GameDataPaths.TextMapGisub(game, language.ToUpperInvariant());

            try
            {
                // Only the header here. The loader authenticates the whole pack off the UI thread.
                using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                var header = ProtectedFileFormat.ReadHeaderAny(file);
                const int BlockBytes = 16; // v2 uses AES-CBC with padding.
                long payload = file.Length - ProtectedFileFormat.HeaderSize;
                if (header.version != ProtectedFileFormat.HeaderVersion2ServerKey
                    || header.category != ProtectedFileFormat.FileCategory.CustomTranslation
                    || payload <= 0 || payload % BlockBytes != 0) return SetupPackState.Missing;

                // Older installs can lack a record.
                // FileSizeBytes measures the download before local encryption.
                if (!File.Exists(PackRecord.PathFor(path))) return SetupPackState.Unconfirmed;
                return PackRecord.Read(path) != null ? SetupPackState.Installed : SetupPackState.Missing;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return SetupPackState.Missing;
            }
        }

        internal static string FindFileVersionId(
            IReadOnlyDictionary<string, ManifestEntry> manifest, string game, string language)
        {
            if (manifest == null || string.IsNullOrWhiteSpace(game) || string.IsNullOrWhiteSpace(language))
                return null;
            // Use lowercase server IDs in manifest keys.
            string key = $"{game.ToLowerInvariant()}/{language.ToLowerInvariant()}";
            return manifest.TryGetValue(key, out var entry) && !string.IsNullOrWhiteSpace(entry?.FileVersionId)
                ? entry.FileVersionId
                : null;
        }

        private readonly KaptionApiClient _api;
        private readonly LicenseService _license;
        private readonly IFileProtectionService _protector;
        private static readonly object _manifestLock = new object();

        // Startup and bootstrap can request the same pack concurrently. Serialize across instances before touching
        // the shared .plain.part file so the second caller sees the updated manifest and skips the download.
        private static readonly SemaphoreSlim _syncGate = new SemaphoreSlim(1, 1);

        private static (string Pack, long At) _lastGood;

        // Reuse the startup check when bootstrap requests the same pack right after it.
        private static readonly TimeSpan CheckReuse = TimeSpan.FromMinutes(1);

        internal static bool JustChecked(string game, string language) =>
            _lastGood is var (pack, at) && string.Equals(pack, $"{game}/{language}", StringComparison.OrdinalIgnoreCase) && Environment.TickCount64 - at < CheckReuse.TotalMilliseconds;

        public DictionarySyncService(
            KaptionApiClient api,
            LicenseService license,
            IFileProtectionService protector)
        {
            _api = api ?? throw new ArgumentNullException(nameof(api));
            _license = license ?? throw new ArgumentNullException(nameof(license));
            _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        }

        /// <summary>
        /// Keep the old pack until its replacement is ready.
        /// The next sync resumes an interrupted repair.
        /// </summary>
        public async Task<DictionarySyncResult> SyncAsync(
            string game, string language, CancellationToken ct, FileRepair repair = FileRepair.None)
        {
            var result = new DictionarySyncResult();
            var syncWatch = Stopwatch.StartNew();

            if (string.IsNullOrWhiteSpace(game) || string.IsNullOrWhiteSpace(language))
            {
                Logger.Log.Info("DictionarySync: skipped — game or language not configured.");
                result.Messages.Add("Sync skipped: game or language not configured.");
                result.Status = DictionarySyncStatus.NotConfigured;
                return result;
            }

            await _syncGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
            if (repair != FileRepair.None)
            {
                _lastGood = default;
                SaveManifest(MarkForRepair(LoadManifest(), game, language, repair));
            }

            // A signed-out request would only produce a 401 during offline startup.
            var session = _license.CurrentActivation;
            if (session == null || string.IsNullOrEmpty(session.DeviceSessionJwt))
            {
                Logger.Log.Info("DictionarySync: skipped — no active license session.");
                result.Messages.Add("Sync skipped: not activated.");
                result.Status = DictionarySyncStatus.NotSignedIn;
                return result;
            }

            Logger.Log.Info(
                $"DictionarySync: starting for {game}/{language} " +
                $"(tier={session.EffectiveTier ?? "?"}) " +
                $"→ {GameDataPaths.GameDir(game)}");

            // Without the distribution key, downloads would leave unreadable data on disk.
            byte[] distKey = session.DistributionKey;
            if (distKey == null || distKey.Length != 32)
            {
                result.Messages.Add("Sync skipped: distribution key missing — re-activate to refresh.");
                result.Status = DictionarySyncStatus.KeyMissing;
                Logger.Log.Warn(
                    "DictionarySync: ActivationData.DistributionKey is null/wrong-length — " +
                    "this account was activated against an older backend. Sign out + sign in.");
                return result;
            }

            // The server has already filtered the list by access tier.
            IReadOnlyList<FileMetadata> remoteFiles;
            try
            {
                remoteFiles = await _api.GetFilesAsync(session.DeviceSessionJwt, game, language, ct)
                    .ConfigureAwait(false);
            }
            catch (UnauthorizedException ex)
            {
                Logger.Log.Warn($"DictionarySync: file listing returned 401 — session likely revoked. {ex.Message}");
                // Notify LicenseService of revocation between
                // heartbeats so the player can sign in again.
                try { _license?.ReportRemoteRevocation($"DictionarySync 401: {ex.Message}", session.DeviceSessionJwt); } catch { }
                result.Messages.Add("Sync failed: please sign in again.");
                result.Status = DictionarySyncStatus.NotSignedIn;
                result.Failed++;
                return result;
            }
            catch (ForbiddenException ex)
            {
                // A 403 denies pack access without invalidating the session.
                Logger.Log.Info($"DictionarySync: /files returned 403 — tier-gated for this account. {ex.Message}");
                result.Messages.Add("Listing returned 403: nothing this account can download.");
                result.Status = DictionarySyncStatus.NothingListed;
                return result;
            }
            catch (ApiUnavailableException ex)
            {
                Logger.Log.Warn($"DictionarySync: network unavailable: {ex.Message}");
                result.Messages.Add("Sync failed: offline. Cached dictionaries still work.");
                result.Status = DictionarySyncStatus.Offline;
                result.Failed++;
                return result;
            }
            catch (Exception ex)
            {
                if (IsRateLimit(ex)) Logger.Log.Warn($"DictionarySync: the listing was rate limited: {ex.Message}");
                else Logger.Log.Error($"DictionarySync: unexpected listing failure: {ex}");
                result.Messages.Add("Sync failed: " + ex.Message);
                result.Status = DictionarySyncStatus.Failed;
                result.Failed++;
                return result;
            }

            // An empty beta catalogue can mean the first pack is still pending.
            PackAvailability.Record(game, language, remoteFiles?.Count ?? 0);

            if (remoteFiles == null || remoteFiles.Count == 0)
            {
                // Local builds can exist even when the server offers no downloads.
                // Record the distinction for support.
                Logger.Log.Info(
                    $"DictionarySync: server returned no files for {game}/{language} " +
                    $"(tier={session.EffectiveTier ?? "?"}). " +
                    "Existing local packs come from the bundled seed data, not the backend.");
                result.Messages.Add("No packs listed for this game and language yet.");
                result.Status = DictionarySyncStatus.NothingListed;
                return result;
            }

            Logger.Log.Info(
                $"DictionarySync: server returned {remoteFiles.Count} file(s) for {game}/{language}.");

            GameDataPaths.EnsureRoot();
            var manifest = LoadManifest();
            if (repair != FileRepair.None) MarkForRepair(manifest, game, language, repair);   // a full disk may have kept the first save out

            foreach (var meta in remoteFiles)
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    await SyncOneAsync(meta, distKey, manifest, result, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (ApiValidationException ex) when ((int)ex.StatusCode == 404)
                {
                    // A listed file can disappear before download.
                    // Skip it until the next catalogue refresh.
                    Logger.Log.Info(
                        $"DictionarySync: {meta.Game}/{meta.Language} v{meta.Version} returned 404 — pack removed server-side, skipping.");
                    result.Messages.Add($"{meta.Game}/{meta.Language}: no longer available (removed).");
                    result.Skipped++;
                }
                catch (ForbiddenException ex)
                {
                    // Access can change after listing.
                    // Show the pack as locked and count it as skipped.
                    Logger.Log.Info(
                        $"DictionarySync: {meta.Game}/{meta.Language} 403 on download — tier-gated: {ex.Message}");
                    result.Skipped++;
                }
                catch (UnauthorizedException ex)
                {
                    Logger.Log.Warn($"DictionarySync: {meta.Game}/{meta.Language} download returned 401 — session likely revoked. {ex.Message}");
                    try { _license?.ReportRemoteRevocation($"DictionarySync 401: {ex.Message}", session.DeviceSessionJwt); } catch { }
                    result.Messages.Add("Sync failed: please sign in again.");
                    result.Status = DictionarySyncStatus.NotSignedIn;
                    result.Failed++;
                }
                catch (Exception ex) when (SafeFile.IsDiskFull(ex))
                {
                    result.MissingBytes = SafeFile.MissingOr(ex, GameDataPaths.GameDir(meta.Game), BytesNeeded(meta), meta.Size);
                    Logger.Log.Warn($"DictionarySync: no room for {meta.Game}/{meta.Language}: {result.MissingBytes:N0} bytes more needed.");
                    result.Messages.Add($"Failed to sync {meta.Game}/{meta.Language}: the disk is full.");
                    result.Status = DictionarySyncStatus.DiskFull;
                    result.Failed++;
                }
                catch (Exception ex) when (IsRateLimit(ex) || SafeFile.IsHeld(ex))
                {
                    Logger.Log.Warn($"DictionarySync: {meta.Game}/{meta.Language} not installed this time, the next sync tries again: {ex.Message}");
                    result.Messages.Add($"Failed to sync {meta.Game}/{meta.Language}: {ex.Message}");
                    result.Status = DictionarySyncStatus.Failed;
                    result.Failed++;
                }
                catch (ApiUnavailableException ex)
                {
                    // A later sync can resume the download while the existing
                    // pack stays usable (KAPTION-DESKTOP-3).
                    Logger.Log.Warn($"DictionarySync: {meta.Game}/{meta.Language} download failed on the network: " +
                                    $"{ex.Message} ({ex.InnerException?.GetType().Name})");
                    result.Messages.Add($"Failed to sync {meta.Game}/{meta.Language}: {ex.Message}");
                    result.Status = DictionarySyncStatus.Failed;
                    result.Failed++;
                }
                catch (Exception ex)
                {
                    // Pass the exception so Sentry groups by throw site instead of pack ID.
                    Logger.Log.Error($"DictionarySync: sync of {meta.FileVersionId} threw: {ex.Message}", ex);
                    result.Messages.Add($"Failed to sync {meta.Game}/{meta.Language}: {ex.Message}");
                    result.Status = DictionarySyncStatus.Failed;
                    result.Failed++;
                }
            }

            result.SettleAfterDownloads();

            // Record the story notice before saving the manifest. After interruption the once-per-version marker
            // prevents duplicates, while saving first could lose the notice entirely.
            try { await TellNewStoryAsync(Notices.NewStoryNotices.Default, game, language, result, ct).ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log.Warn($"DictionarySync: new story notice failed (non-fatal): {ex.Message}"); }

            SaveManifest(manifest);

            syncWatch.Stop();
            Logger.Log.Info(
                $"DictionarySync: done in {syncWatch.ElapsedMilliseconds} ms — " +
                $"downloaded={result.Downloaded} upToDate={result.UpToDate} relabelled={result.Relabelled} " +
                $"skipped={result.Skipped} failed={result.Failed}");
            if (result.Failed == 0 && result.Downloaded + result.Relabelled + result.UpToDate > 0) _lastGood = ($"{game}/{language}", Environment.TickCount64);
            return result;
            }
            finally
            {
                _syncGate.Release();
                // The list kept for the next scans is older than what this sync found.
                if (result.Downloaded + result.Relabelled + result.Skipped > 0 || result.Status == DictionarySyncStatus.NothingListed)
                    DictionaryInventoryService.ForgetCatalog();
                // Offline or signed out is not a failed download.
                if (result.Status is DictionarySyncStatus.Failed or DictionarySyncStatus.DiskFull)
                    Usage.UsageCounters.Default.Add(Usage.UsageItems.SyncFailed);
            }
        }

        private Task SyncOneAsync(
            FileMetadata meta,
            byte[] distKey,
            Dictionary<string, ManifestEntry> manifest,
            DictionarySyncResult result,
            CancellationToken ct)
        {
            var ops = new PackOps
            {
                Download = (m, plaintextPath, progress, token) => _api.DownloadFileAsync(
                    _license.CurrentActivation?.DeviceSessionJwt, m, plaintextPath, progress, token, distributionKey: distKey),
                // Streaming uses a roughly 16 KB buffer instead of
                // holding both 80 MB copies of a Polish pack.
                Encrypt = (plaintextPath, finalPath) => _protector.EncryptFileStreaming(plaintextPath, finalPath),
                // Read the plaintext hash once from installed packs without a record.
                HashInstalledPack = localPath =>
                {
                    try
                    {
                        using var plain = _protector.OpenDecryptStream(localPath);
                        return PackRecord.Sha256OfStream(plain);
                    }
                    catch (Exception ex)
                    {
                        Logger.Log.Warn($"DictionarySync: could not read the installed pack {localPath} to compare it: {ex.Message}");
                        return null;
                    }
                },
                InvalidateCaches = (game, language) => GameDataUpdateService.InvalidateDownstreamCaches(
                    GameDataPaths.GameDir(game), language, preserveTargetGisub: true),
                FinalPath = (game, language) =>
                {
                    GameDataPaths.EnsureGameDir(game);
                    return GameDataPaths.TextMapGisub(game, language.ToUpperInvariant());
                },
                CheckRoom = m => SafeFile.RequireRoom(GameDataPaths.GameDir(m.Game), BytesNeeded(m)),
            };
            return SyncOneCoreAsync(meta, manifest, result, ops, ct);
        }

        internal sealed class PackOps
        {
            public Func<FileMetadata, string, IProgress<double>, CancellationToken, Task> Download;
            public Action<string, string> Encrypt;
            /// <summary>
            /// Hash decrypted bytes. Null means the installed pack could not be read.
            /// </summary>
            public Func<string, string> HashInstalledPack;
            public Func<string, string, int> InvalidateCaches;
            public Func<string, string, string> FinalPath;
            public Action<FileMetadata> CheckRoom;
        }

        // Reserve space for plaintext and protected copies, less existing bytes.
        internal static long BytesNeeded(FileMetadata meta)
        {
            var dir = new DirectoryInfo(GameDataPaths.GameDir(meta.Game));
            string lang = meta.Language.ToUpperInvariant();
            long part = dir.Exists ? dir.EnumerateFiles($"TextMap{lang}.gisub.plain*.part").Sum(f => f.Length) : 0;
            return Math.Max(0, 2 * meta.Size - part);
        }

        internal static bool IsRateLimit(Exception ex) => ex is RateLimitedException || (ex is ApiValidationException v && (int)v.StatusCode == 429);

        // Keep the manifest row during repair so bundle pairing survives an interruption.
        internal static Dictionary<string, ManifestEntry> MarkForRepair(
            Dictionary<string, ManifestEntry> manifest, string game, string language, FileRepair repair)
        {
            if (manifest.TryGetValue(ManifestKey(game, language), out var row) && row != null)
            {
                row.Refetch = true;
                if (repair == FileRepair.Damaged) row.RepairedSha256 = row.FileSha256;
            }
            return manifest;
        }

        // Do not repeat a damage repair for the same published file.
        internal static bool MayRepairDamage(string game, string language) =>
            !LoadManifest().TryGetValue(ManifestKey(game, language), out var row) || row == null || row.Refetch || !row.WasRepaired;

        internal static async Task SyncOneCoreAsync(
            FileMetadata meta,
            Dictionary<string, ManifestEntry> manifest,
            DictionarySyncResult result,
            PackOps ops,
            CancellationToken ct)
        {
            string key = ManifestKey(meta);
            ManifestEntry existing = manifest.TryGetValue(key, out var e) ? e : null;
            bool localExists = existing != null && File.Exists(existing.LocalPath);

            // Each publish uses a random IV. Compare plaintext hashes to detect unchanged content across revisions,
            // or reuse an identical published file under its new version.
            var record = localExists ? PackRecord.Read(existing.LocalPath) : null;
            bool computedHash = false;
            string computedPackSha = null;
            var (action, reason) = PackSyncDecision.Decide(existing, localExists, meta, record, () =>
            {
                computedHash = true;
                computedPackSha = ops.HashInstalledPack?.Invoke(existing.LocalPath);
                return computedPackSha;
            });

            if (action == PackSyncAction.UpToDate)
            {
                Logger.Log.Info(
                    $"DictionarySync: up-to-date — {meta.Game}/{meta.Language} v{meta.Version} " +
                    $"already cached at {existing.LocalPath} " +
                    $"(downloaded {FormatRelative(existing.DownloadedAtUnix)}, sha matches).");
                result.UpToDate++;
                return;
            }

            if (action == PackSyncAction.Relabel)
            {
                string previous = existing.Version;
                manifest[key] = new ManifestEntry
                {
                    Game = existing.Game ?? meta.Game,
                    Language = existing.Language ?? meta.Language,
                    Version = meta.Version,
                    FileVersionId = meta.FileVersionId,
                    FileSha256 = meta.Sha256,
                    LocalPath = existing.LocalPath,
                    DownloadedAtUnix = existing.DownloadedAtUnix,
                    FileSizeBytes = meta.Size,
                    RepairedSha256 = existing.WasRepaired ? meta.Sha256 : null,
                };
                PackRecord.Write(existing.LocalPath, record?.PackSha256 ?? (computedHash ? computedPackSha : null) ?? meta.ContentSha256,
                    meta.Sha256, meta.Size);
                Logger.Log.Info(
                    $"DictionarySync: pack unchanged, version relabelled — {meta.Game}/{meta.Language} v{previous} → v{meta.Version} " +
                    $"({reason}); no download, no index rebuild.");
                result.Relabelled++;
                NoteVersionChange(result, meta, previous);
                return;
            }

            // Stage plaintext separately so a failed
            // re-encryption cannot damage the installed pack.
            string finalPath = ops.FinalPath(meta.Game, meta.Language);
            string plaintextTmp = finalPath + ".plain";
            ops.CheckRoom?.Invoke(meta);

            Logger.Log.Info(
                $"DictionarySync: downloading {meta.Game}/{meta.Language} v{meta.Version} " +
                $"({meta.Size:N0} bytes, reason={reason}, id={meta.FileVersionId}) → {finalPath}");

            var fileWatch = Stopwatch.StartNew();

            // The download client removes the KAPD layer in place.
            PublishProgress(new DownloadProgressInfo(meta.Game, meta.Language, 0, meta.Size));
            try
            {
                await ops.Download(meta, plaintextTmp, new PackProgress(meta.Game, meta.Language, meta.Size), ct).ConfigureAwait(false);
            }
            finally
            {
                PublishProgress(null);
            }

            long downloadedBytes = File.Exists(plaintextTmp) ? new FileInfo(plaintextTmp).Length : 0;
            long downloadMs = fileWatch.ElapsedMilliseconds;
            double mbPerSec = downloadMs > 0 && downloadedBytes > 0
                ? (downloadedBytes / 1_048_576.0) / (downloadMs / 1000.0)
                : 0;
            Logger.Log.Info(
                $"DictionarySync: fetched {downloadedBytes:N0} plaintext bytes in " +
                $"{downloadMs} ms ({mbPerSec:0.#} MB/s). Re-encrypting machine-bound...");

            // Hash before re-encryption so identical future revisions can be relabelled.
            string packSha = null;
            try { packSha = File.Exists(plaintextTmp) ? PackRecord.Sha256OfFile(plaintextTmp) : null; }
            catch (Exception ex) { Logger.Log.Warn($"DictionarySync: could not hash {plaintextTmp}: {ex.Message}"); }
            if (packSha != null && meta.ContentSha256 != null && !string.Equals(packSha, meta.ContentSha256, StringComparison.OrdinalIgnoreCase))
                Logger.Log.Warn($"DictionarySync: {meta.Game}/{meta.Language} v{meta.Version} pack_sha256 {meta.ContentSha256} does not match the downloaded pack ({packSha}).");

            var encryptWatch = Stopwatch.StartNew();
            try
            {
                ops.Encrypt(plaintextTmp, finalPath);
            }
            finally
            {
                TryDelete(plaintextTmp);
            }
            encryptWatch.Stop();

            long finalSize = File.Exists(finalPath) ? new FileInfo(finalPath).Length : 0;
            fileWatch.Stop();
            Logger.Log.Info(
                $"DictionarySync: installed {meta.Game}/{meta.Language} v{meta.Version} — " +
                $"{finalSize:N0} bytes (encrypt {encryptWatch.ElapsedMilliseconds} ms, " +
                $"total {fileWatch.ElapsedMilliseconds} ms) at {finalPath}");
            PackRecord.Write(finalPath, packSha, meta.Sha256, meta.Size);

            // Invalidate only derived caches. Preserve the newly installed source pack.
            try
            {
                int invalidated = ops.InvalidateCaches?.Invoke(meta.Game, meta.Language) ?? 0;
                if (invalidated > 0)
                {
                    Logger.Log.Info(
                        $"DictionarySync: removed {invalidated} file(s) built from the previous pack.");
                }
            }
            catch (Exception invEx)
            {
                Logger.Log.Warn($"DictionarySync: cache invalidation failed (non-fatal): {invEx.Message}");
            }

            manifest[key] = new ManifestEntry
            {
                Game = meta.Game,
                Language = meta.Language,
                Version = meta.Version,
                FileVersionId = meta.FileVersionId,
                FileSha256 = meta.Sha256,
                LocalPath = finalPath,
                DownloadedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                FileSizeBytes = meta.Size,
                RepairedSha256 = existing?.RepairedSha256,
            };
            result.Downloaded++;
            NoteVersionChange(result, meta, existing?.Version);
        }

        // Fetch release notes only for a pending notice.
        // Without notes assume a complete release and leave unknown parts missing.
        private static async Task TellNewStoryAsync(Notices.NewStoryNotices notices, string game, string language, DictionarySyncResult result, CancellationToken ct)
        {
            long? missing = notices.VersionToCheck(game, language, result.VersionChanges) is { } version
                ? await Views.Shell.DashboardFeeds.MissingLinesAsync(game, version, ct).ConfigureAwait(false) : null;
            notices.Offer(result.VersionChanges, DateTimeOffset.UtcNow, missing >= Notices.NewStoryRules.PartMissingMin);
            // Not after a failed or refused download: the notes then speak of a pack this PC does not have.
            if (missing < Notices.NewStoryRules.PartMissingMin && result is { Failed: 0, Skipped: 0 }) notices.RestArrived(game, DateTimeOffset.UtcNow);
        }

        private static void NoteVersionChange(DictionarySyncResult result, FileMetadata meta, string previousVersion)
        {
            if (string.IsNullOrWhiteSpace(previousVersion) || string.Equals(previousVersion, meta.Version, StringComparison.OrdinalIgnoreCase)) return;
            result.VersionChanges.Add(new Notices.PackVersionChange(meta.Game, meta.Language, previousVersion, meta.Version));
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

        private static Dictionary<string, ManifestEntry> LoadManifest()
        {
            lock (_manifestLock)
            {
                if (!File.Exists(ManifestPath))
                    return new Dictionary<string, ManifestEntry>(StringComparer.OrdinalIgnoreCase);

                try
                {
                    string json = File.ReadAllText(ManifestPath);
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, ManifestEntry>>(json, JsonDefaults.Options);
                    return loaded ?? new Dictionary<string, ManifestEntry>(StringComparer.OrdinalIgnoreCase);
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"DictionarySync: manifest load failed ({ex.Message}); starting fresh.");
                    return new Dictionary<string, ManifestEntry>(StringComparer.OrdinalIgnoreCase);
                }
            }
        }

        private static void SaveManifest(Dictionary<string, ManifestEntry> manifest)
        {
            lock (_manifestLock)
            {
                try
                {
                    GameDataPaths.EnsureRoot();
                    SafeFile.WriteAllText(ManifestPath, JsonSerializer.Serialize(manifest, JsonDefaults.Indented));
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"DictionarySync: manifest save failed: {ex.Message}");
                }
            }
        }

        private static string ManifestKey(FileMetadata meta) => ManifestKey(meta.Game, meta.Language);

        private static string ManifestKey(string game, string language) => $"{game.ToLowerInvariant()}/{language.ToLowerInvariant()}";

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException ex) { Logger.Log.Warn($"DictionarySync: could not delete {path}: {ex.Message}"); }
            catch (UnauthorizedAccessException ex) { Logger.Log.Warn($"DictionarySync: access denied deleting {path}: {ex.Message}"); }
        }

        public sealed class ManifestEntry
        {
            public string Game { get; set; }
            public string Language { get; set; }
            public string Version { get; set; }
            public string FileVersionId { get; set; }
            /// <summary>
            /// An upsert can preserve FileVersionId. Hash the encrypted download to detect republication.
            /// A missing hash forces a fresh download.
            /// </summary>
            public string FileSha256 { get; set; }
            public string LocalPath { get; set; }
            public long DownloadedAtUnix { get; set; }
            public long FileSizeBytes { get; set; }
            /// <summary>Retry unreadable files even when the version matches.</summary>
            public bool Refetch { get; set; }
            /// <summary>
            /// Remember which encrypted file has already had its one damage retry.
            /// </summary>
            public string RepairedSha256 { get; set; }

            internal bool WasRepaired => !string.IsNullOrEmpty(RepairedSha256)
                && string.Equals(RepairedSha256, FileSha256, StringComparison.OrdinalIgnoreCase);
        }
    }
}
