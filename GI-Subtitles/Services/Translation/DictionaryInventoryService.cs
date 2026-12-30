using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Models;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Security;

namespace GI_Subtitles.Services.Translation
{
    public sealed class DictionaryInventoryResult
    {
        public List<TranslationPackInfo> Packs { get; } = new List<TranslationPackInfo>();

        public int InstalledLocalCacheWithSource { get; internal set; }

        public int InstalledLocalCacheOrphan { get; internal set; }

        public int InstalledLocalCache => InstalledLocalCacheWithSource + InstalledLocalCacheOrphan;

        public int InstalledPaidCached { get; internal set; }
        public int RemoteAvailable { get; internal set; }
        public int RemoteLocked { get; internal set; }
        public bool RemoteQueryOk { get; internal set; }
        /// <summary>
        /// Keep English diagnostics in the log. The banner localizes RemoteStatus.
        /// </summary>
        public string RemoteQueryError { get; internal set; }
        public DictionarySyncStatus RemoteStatus { get; internal set; }
    }

    // Scan off the UI thread. Prefer installed downloads over local builds, then available packs over locked ones.
    // Keep remote metadata on installed rows so the UI can still offer updates.
    public sealed partial class DictionaryInventoryService
    {
        // Reuse manifest game tags across scans to avoid allocating a list per catalogue row.
        private static readonly (string Tag, string Display)[] KnownGames = BuildKnownGames();

        private static (string Tag, string Display)[] BuildKnownGames()
        {
            var profiles = Detection.GameRegionProfile.RegisteredProfiles;
            var arr = new (string Tag, string Display)[profiles.Count];
            for (int i = 0; i < profiles.Count; i++)
                arr[i] = (profiles[i].GameId, profiles[i].DisplayName ?? profiles[i].GameId);
            return arr;
        }

        // This order determines the fallback language list in the UI.
        private static readonly Dictionary<string, string> LangDisplay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "PL",  "Polski" },
            { "EN",  "English" },
            { "DE",  "Deutsch" },
            { "ES",  "Español" },
            { "FR",  "Français" },
            { "ID",  "Bahasa Indonesia" },
            { "JP",  "日本語" },
            { "KR",  "한국어" },
            { "PT",  "Português" },
            { "RU",  "Русский" },
            { "TH",  "ไทย" },
            { "VI",  "Tiếng Việt" },
            { "CHS", "简体中文" },
            { "CHT", "繁體中文" },
        };

        // Use the last TextMap code as the target language in both single and paired filenames.
        [GeneratedRegex(
            @"^TextMap[A-Z]+_TextMap(?<lang>[A-Z]+)(?:\.v\d+)?\.(gisub|json)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex PairedTargetRegex();

        [GeneratedRegex(
            @"^TextMap(?<lang>[A-Z]+)\.(gisub|json)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex SoloLangRegex();

        private static string KaptionRoot => Data.GameDataPaths.Root;

        private readonly KaptionApiClient _api;
        private readonly LicenseService _license;

        public DictionaryInventoryService(KaptionApiClient api, LicenseService license)
        {
            _api = api;
            _license = license;
        }

        // A start scans three times within seconds (the page, the finished sync, the check for the chosen language).
        // Refresh and a finished download ask again at once.
        private static readonly TimeSpan CatalogReuse = TimeSpan.FromSeconds(30);

        private static readonly Lock CatalogLock = new();
        private static string _loggedOrigins;
        private static (string Session, long At, Task<IReadOnlyList<FileMetadata>> Files) _catalog;

        private Task<IReadOnlyList<FileMetadata>> CatalogAsync(string session, CancellationToken ct)
        {
            lock (CatalogLock)
            {
                if (_catalog.Session != session || _catalog.Files is null or { IsCompleted: true, IsCompletedSuccessfully: false }
                    || Environment.TickCount64 - _catalog.At > CatalogReuse.TotalMilliseconds)
                    _catalog = (session, Environment.TickCount64, _api.GetFilesAsync(session, null, null, CancellationToken.None));
                return _catalog.Files.WaitAsync(ct);
            }
        }

        internal static void ForgetCatalog()
        {
            lock (CatalogLock) _catalog = default;
        }

        /// <summary>Remote failure must leave local packs visible.</summary>
        public async Task<DictionaryInventoryResult> ScanAsync(CancellationToken ct)
        {
            var result = new DictionaryInventoryResult();
            // Merge rows by case-insensitive game and language.
            var byKey = new Dictionary<string, TranslationPackInfo>(StringComparer.OrdinalIgnoreCase);

            // A sibling language map identifies the source of a local cache.
            // Missing sources leave an orphan cache.
            foreach (var (gameTag, gameDisplay) in KnownGames)
            {
                var dir = Path.Combine(KaptionRoot, gameTag);
                if (!Directory.Exists(dir)) continue;

                // Enumerate once so sibling checks do not repeat disk I/O.
                var gisubFiles = Directory.EnumerateFiles(dir, "*.gisub").ToList();
                var jsonFiles  = Directory.EnumerateFiles(dir, "*.json").ToList();

                // The first scan can precede encryption.
                // Include plaintext maps but skip the input language and protected duplicates.
                string inputLang = (Config.Get("Input", "EN") ?? "EN").ToUpperInvariant();
                var candidates = new List<string>(gisubFiles.Count + jsonFiles.Count);
                candidates.AddRange(gisubFiles);
                foreach (var j in jsonFiles)
                {
                    string candLang = InferTargetLanguageFromFilename(Path.GetFileName(j));
                    if (candLang == null) continue;
                    if (string.Equals(candLang, inputLang, StringComparison.OrdinalIgnoreCase)) continue;
                    if (File.Exists(Path.ChangeExtension(j, ".gisub"))) continue;
                    candidates.Add(j);
                }

                foreach (var file in candidates)
                {
                    string lang = InferTargetLanguageFromFilename(Path.GetFileName(file));
                    if (lang == null) continue;

                    var pack = EnsurePack(byKey, gameTag, gameDisplay, lang);
                    if (pack.Source != TranslationPackSource.PaidCached)
                        pack.Source = TranslationPackSource.LocalCache;

                    // The dictionary usually outweighs supporting indexes. Migration may remove a file during the scan,
                    // so let the next pass find its protected replacement.
                    long length;
                    DateTime lastWrite;
                    string fullName;
                    try
                    {
                        var fi = new FileInfo(file);
                        length = fi.Length;
                        lastWrite = fi.LastWriteTime;
                        fullName = fi.FullName;
                    }
                    catch (FileNotFoundException) { continue; }
                    catch (IOException) { continue; }

                    if (length > pack.LocalSize)
                    {
                        pack.LocalPath = fullName;
                        pack.LocalSize = length;
                        pack.LocalModifiedAt = lastWrite;
                    }
                }

                // Determine provenance only after choosing the final local path.
                foreach (var pack in byKey.Values.Where(p => p.Game.Equals(gameTag, StringComparison.OrdinalIgnoreCase)
                                                          && p.Source == TranslationPackSource.LocalCache))
                {
                    FillLocalSourceFor(pack, dir, jsonFiles, gisubFiles);
                }
            }

            // Local builds and downloads share a folder.
            // The manifest identifies which files came from the server.
            var manifest = DictionarySyncService.GetManifestSnapshot();
            foreach (var entry in manifest.Values)
            {
                if (entry == null || string.IsNullOrEmpty(entry.LocalPath)) continue;
                if (!File.Exists(entry.LocalPath)) continue;

                string gameTag = entry.Game;
                string gameDisplay = Detection.GameRegionProfile.DisplayNameOf(gameTag);
                string lang = entry.Language?.ToUpperInvariant();
                if (string.IsNullOrEmpty(lang)) continue;

                var pack = EnsurePack(byKey, gameTag, gameDisplay, lang);
                pack.Source = TranslationPackSource.PaidCached;

                var fi = new FileInfo(entry.LocalPath);
                pack.LocalPath = fi.FullName;
                pack.LocalSize = fi.Length;
                pack.LocalModifiedAt = fi.LastWriteTime;

                // Compare the installed manifest version with the catalogue
                // version to decide whether to offer an update.
                pack.LocalVersion = entry.Version;
                pack.RemoteFileVersionId = entry.FileVersionId;
                pack.SourceFilePath = $"r2://kaption-files/dict/{gameTag.ToLowerInvariant()}/{lang.ToLowerInvariant()}/{entry.Version}.gisub-dist";
                pack.SourceFileSize = entry.FileSizeBytes;
                pack.SourceModifiedAt = DateTimeOffset.FromUnixTimeSeconds(entry.DownloadedAtUnix).LocalDateTime;
            }

            var session = _license?.CurrentActivation;
            if (_api != null && session != null && !string.IsNullOrEmpty(session.DeviceSessionJwt))
            {
                try
                {
                    // Omitting both filters requests the latest version
                    // of every game and language pair.
                    var remote = await CatalogAsync(session.DeviceSessionJwt, ct).ConfigureAwait(false);

                    string userTier = session.EffectiveTier ?? "free_beta";

                    foreach (var meta in remote ?? (IReadOnlyList<FileMetadata>)Array.Empty<FileMetadata>())
                    {
                        if (string.IsNullOrWhiteSpace(meta.Game) || string.IsNullOrWhiteSpace(meta.Language))
                            continue;
                        string gameDisplay = Detection.GameRegionProfile.DisplayNameOf(meta.Game);
                        var pack = EnsurePack(byKey, meta.Game, gameDisplay, meta.Language);

                        pack.RemoteFileVersionId = meta.FileVersionId;
                        pack.RemoteVersion = meta.Version;
                        pack.RemoteSize = meta.Size;
                        pack.RemoteMinTier = meta.MinTier;
                        pack.RemoteUnlocked = TierAtLeast(userTier, meta.MinTier);

                        // Remote metadata must preserve the installed source.
                        if (!pack.IsInstalled)
                        {
                            pack.Source = pack.RemoteUnlocked
                                ? TranslationPackSource.RemoteAvailable
                                : TranslationPackSource.RemoteLocked;
                        }
                    }
                    result.RemoteQueryOk = true;
                }
                catch (UnauthorizedException ex)
                {
                    result.RemoteQueryError = "Session expired — sign in again to see the full catalog.";
                    result.RemoteStatus = DictionarySyncStatus.NotSignedIn;
                    Logger.Log.Warn($"Inventory: /files returned 401 — {ex.Message}");
                    // Stop using a session the server has rejected.
                    try { _license?.ReportRemoteRevocation($"Inventory /files 401: {ex.Message}", session.DeviceSessionJwt); } catch { }
                }
                catch (ForbiddenException ex)
                {
                    // A 403 leaves the session valid. Keep local packs visible.
                    result.RemoteQueryError = "Listing returned 403: no remote packs for this account.";
                    result.RemoteStatus = DictionarySyncStatus.NothingListed;
                    Logger.Log.Info($"Inventory: /files returned 403 — tier-gated. {ex.Message}");
                }
                catch (ApiUnavailableException ex)
                {
                    result.RemoteQueryError = "Offline — showing local packs only.";
                    result.RemoteStatus = DictionarySyncStatus.Offline;
                    Logger.Log.Warn($"Inventory: network unavailable: {ex.Message}");
                }
                catch (Exception ex)
                {
                    result.RemoteQueryError = "Server temporarily unavailable.";
                    // A catalogue lookup transfers no pack, so report connectivity
                    // trouble without implying a failed download.
                    result.RemoteStatus = DictionarySyncStatus.Offline;
                    Logger.Log.Warn($"Inventory: unexpected remote error: {ex.Message}");
                }
            }
            else
            {
                result.RemoteQueryError = "Not signed in — showing local packs only.";
                result.RemoteStatus = DictionarySyncStatus.NotSignedIn;
            }

            foreach (var pack in byKey.Values.OrderBy(p => p.Game).ThenBy(p => p.Language))
            {
                if (string.IsNullOrEmpty(pack.LanguageDisplayName))
                    pack.LanguageDisplayName = BuildLanguageDisplay(pack.Language);

                switch (pack.Source)
                {
                    case TranslationPackSource.LocalCache:
                        if (pack.HasLocalSource) result.InstalledLocalCacheWithSource++;
                        else                    result.InstalledLocalCacheOrphan++;
                        break;
                    case TranslationPackSource.PaidCached: result.InstalledPaidCached++; break;
                    case TranslationPackSource.RemoteAvailable: result.RemoteAvailable++; break;
                    case TranslationPackSource.RemoteLocked: result.RemoteLocked++; break;
                }
                result.Packs.Add(pack);
            }

            Logger.Log.Info(
                $"Inventory: {result.Packs.Count} translation packs — " +
                $"{result.InstalledLocalCacheWithSource} local-built (source present), " +
                $"{result.InstalledLocalCacheOrphan} local-built (orphan cache), " +
                $"{result.InstalledPaidCached} downloaded, " +
                $"{result.RemoteAvailable} remote-available, " +
                $"{result.RemoteLocked} remote-locked. " +
                $"Remote catalog: {(result.RemoteQueryOk ? "ok" : (result.RemoteQueryError ?? "skipped"))}.");

            // Log installed sources only when they change.
            var origins = new System.Text.StringBuilder();
            foreach (var pack in result.Packs.Where(p => p.IsInstalled))
            {
                string origin;
                switch (pack.Source)
                {
                    case TranslationPackSource.PaidCached:
                        origin = pack.LocalVersion != null
                            ? $"downloaded via DictionarySync (manifest version {pack.LocalVersion})"
                            : "downloaded via DictionarySync";
                        break;
                    case TranslationPackSource.LocalCache when pack.HasLocalSource:
                        origin = "built locally (source file present alongside cache)";
                        break;
                    case TranslationPackSource.LocalCache:
                        origin = "ORPHAN cache — source not found on disk; likely migrated from an older install or hand-placed. Kaption cannot prove where the bits came from.";
                        break;
                    default:
                        origin = pack.Source.ToString();
                        break;
                }

                origins.Append(origins.Length > 0 ? "\n" : "").Append(
                    $"Provenance: {pack.Game}/{pack.Language} [{pack.Source}]\n" +
                    $"    cache : {pack.LocalPath} ({pack.SizeLabel}, {pack.LocalModifiedAt:yyyy-MM-dd HH:mm})\n" +
                    $"    source: {(string.IsNullOrEmpty(pack.SourceFilePath) ? "(none on disk)" : $"{pack.SourceFilePath}{(pack.SourceFileSize > 0 ? $" ({FormatBytes(pack.SourceFileSize)}, {pack.SourceModifiedAt:yyyy-MM-dd HH:mm})" : "")}")}\n" +
                    $"    origin: {origin}");
            }
            string installed = origins.ToString();
            if (installed != _loggedOrigins && installed.Length > 0) Logger.Log.Info(_loggedOrigins = installed);

            return result;
        }

        public static string ExplainMissingPack(
            DictionaryInventoryResult scan, string configuredGame, string configuredLang,
            bool isSignedIn, bool remoteCatalogOk)
        {
            if (scan == null) return null;
            if (string.IsNullOrWhiteSpace(configuredGame) || string.IsNullOrWhiteSpace(configuredLang))
                return null;

            var pack = scan.Packs.FirstOrDefault(p =>
                p.Game.Equals(configuredGame, StringComparison.OrdinalIgnoreCase) &&
                p.Language.Equals(configuredLang, StringComparison.OrdinalIgnoreCase));

            // An orphan cache can still provide translations.
            if (pack != null && pack.IsInstalled) return null;

            // Background sync will fetch an available pack. Avoid warning before it finishes.
            if (pack != null && pack.Source == TranslationPackSource.RemoteAvailable) return null;

            string langDisplay = BuildLanguageDisplay(configuredLang);
            string gameDisplay = Detection.GameRegionProfile.DisplayNameOf(configuredGame);

            // Kaption is free. Explain how to obtain access without implying a price.
            if (pack != null && pack.Source == TranslationPackSource.RemoteLocked)
                return Format("Dialog_PackMissing_Locked",
                    "{0} subtitles for {1} are on Kaption's server, but this account can't download them yet. Sign out and back in, or ask on the Discord.",
                    langDisplay, gameDisplay);

            // A signed-out catalogue cannot establish account access.
            // Ask for sign-in without promising a pack.
            if (!isSignedIn)
                return Format("Dialog_PackMissing_SignIn",
                    "No {0} subtitles for {1} are installed, and Kaption isn't signed in. Sign in to check what's available.",
                    langDisplay, gameDisplay);

            if (!remoteCatalogOk)
                return Format("Dialog_PackMissing_Offline",
                    "No {0} subtitles for {1} are installed, and Kaption couldn't reach the server to check what's available. Check your internet connection and try again.",
                    langDisplay, gameDisplay);

            // The Start card already explains when a beta game's first pack is pending.
            if (Games.GameRegistry.IsBeta(configuredGame)) return null;

            // An empty successful catalogue means the pack has not been published.
            return Format("Dialog_PackMissing_NotPublished",
                "No {0} subtitles for {1} are installed, and Kaption hasn't published them yet. Until it does, you'll see the game's English text. Ask on the Discord if you'd like to know when.",
                langDisplay, gameDisplay);
        }

        // TryFindResource needs the UI thread.
        // Fall back to English when dictionaries are unavailable.
        private static string Format(string key, string fallback, string language, string game)
        {
            string text = System.Windows.Application.Current?.TryFindResource(key) as string ?? fallback;
            return string.Format(System.Globalization.CultureInfo.CurrentCulture, text, language, game);
        }

        // Look for a language-specific source.
        // The largest sibling may be the merged cache itself.
        private static void FillLocalSourceFor(
            TranslationPackInfo pack, string gameDir,
            IReadOnlyList<string> jsonFiles, IReadOnlyList<string> gisubFiles)
        {
            if (pack == null || string.IsNullOrEmpty(pack.LocalPath)) return;
            if (!string.IsNullOrEmpty(pack.SourceFilePath)) return;

            string jsonName  = $"TextMap{pack.Language}.json";
            string gisubName = $"TextMap{pack.Language}.gisub";
            string cacheName = Path.GetFileName(pack.LocalPath);

            // Plain JSON is stronger evidence of a local build because
            // translation scripts produce it directly.
            string match = jsonFiles.FirstOrDefault(f =>
                string.Equals(Path.GetFileName(f), jsonName, StringComparison.OrdinalIgnoreCase));

            if (match == null)
            {
                // Encryption may have removed the JSON. A cache cannot serve as its own source.
                match = gisubFiles.FirstOrDefault(f =>
                {
                    string name = Path.GetFileName(f);
                    return string.Equals(name, gisubName, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(name, cacheName, StringComparison.OrdinalIgnoreCase);
                });
            }

            if (match == null) return;

            try
            {
                var fi = new FileInfo(match);
                pack.SourceFilePath = fi.FullName;
                pack.SourceFileSize = fi.Length;
                pack.SourceModifiedAt = fi.LastWriteTime;
            }
            catch
            {
                // A disappearing source should cost only a tooltip.
            }
        }

        private static string FormatBytes(long bytes)
        {
            const long KB = 1024, MB = KB * 1024, GB = MB * 1024;
            if (bytes >= GB) return $"{bytes / (double)GB:0.##} GB";
            if (bytes >= MB) return $"{bytes / (double)MB:0.#} MB";
            if (bytes >= KB) return $"{bytes / (double)KB:0.#} KB";
            return $"{bytes} B";
        }

        private static TranslationPackInfo EnsurePack(
            Dictionary<string, TranslationPackInfo> byKey,
            string gameTag, string gameDisplay, string lang)
        {
            string key = $"{gameTag.ToLowerInvariant()}/{lang.ToUpperInvariant()}";
            if (!byKey.TryGetValue(key, out var pack))
            {
                pack = new TranslationPackInfo
                {
                    Game = gameTag,
                    GameDisplayName = gameDisplay,
                    Language = lang.ToUpperInvariant(),
                    LanguageDisplayName = BuildLanguageDisplay(lang),
                };
                byKey[key] = pack;
            }
            return pack;
        }

        private static string BuildLanguageDisplay(string lang)
        {
            if (string.IsNullOrEmpty(lang)) return lang;
            string code = lang.ToUpperInvariant();
            if (LangDisplay.TryGetValue(code, out var name))
                return $"{name} ({code})";
            return code;
        }

        private static string InferTargetLanguageFromFilename(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return null;

            var pairMatch = PairedTargetRegex().Match(fileName);
            if (pairMatch.Success) return pairMatch.Groups["lang"].Value.ToUpperInvariant();

            var soloMatch = SoloLangRegex().Match(fileName);
            if (soloMatch.Success) return soloMatch.Groups["lang"].Value.ToUpperInvariant();

            return null;
        }

        // Mirror the server's TIER_RANK for display. A server 403 remains authoritative.
        private static bool TierAtLeast(string current, string required)
        {
            if (string.IsNullOrEmpty(required)) return true;
            int c = RankOf(current);
            int r = RankOf(required);
            return c >= r;
        }

        private static int RankOf(string tier)
        {
            if (string.IsNullOrEmpty(tier)) return 0;
            switch (tier.ToLowerInvariant())
            {
                case "free_beta": return 0;
                case "pro":
                case "pro-30d":
                case "pro-180d":
                    return 10;
                case "admin": return 100;
                default: return 0;
            }
        }
    }
}
