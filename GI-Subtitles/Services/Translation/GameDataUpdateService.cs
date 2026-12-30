using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Translation
{
    public enum GameDataUpdateOutcome
    {
        Throttled,
        UpToDate,
        /// <summary>A refreshed language needs a restart prompt.</summary>
        Updated,
        /// <summary>An unmirrored language is an expected result.</summary>
        NotMirrored,
        Failed,
    }

    public sealed class GameDataUpdateLanguageResult
    {
        public string Game { get; internal set; }
        public string Language { get; internal set; }
        public GameDataUpdateOutcome Outcome { get; internal set; }
        public string LocalPath { get; internal set; }
        public string ErrorMessage { get; internal set; }
        internal Exception Error { get; set; }
    }

    public sealed class GameDataUpdateResult
    {
        public List<GameDataUpdateLanguageResult> Languages { get; } = new List<GameDataUpdateLanguageResult>();

        public bool AnyUpdated
        {
            get
            {
                foreach (var l in Languages)
                    if (l.Outcome == GameDataUpdateOutcome.Updated) return true;
                return false;
            }
        }
    }

    /// <summary>
    /// Keep TextMap sidecars backward compatible. A stale record costs an extra request.
    /// </summary>
    public sealed class GameDataMetaSidecar
    {
        [JsonPropertyName("source")]
        public string Source { get; set; } // e.g. "gitlab:Dimbreath/animegamedata2"

        [JsonPropertyName("url")]
        public string Url { get; set; }

        [JsonPropertyName("etag")]
        public string Etag { get; set; }

        [JsonPropertyName("last_modified_header")]
        public string LastModifiedHeader { get; set; }

        [JsonPropertyName("downloaded_at_unix")]
        public long DownloadedAtUnix { get; set; }

        [JsonPropertyName("checked_at_unix")]
        public long CheckedAtUnix { get; set; }

        [JsonPropertyName("file_sha256")]
        public string FileSha256 { get; set; }

        [JsonPropertyName("file_size")]
        public long FileSize { get; set; }

        /// <summary>
        /// Without the dialogue marker, fetch the second Genshin
        /// file once to complete the local map.
        /// </summary>
        [JsonPropertyName("merged")]
        public bool Merged { get; set; }
    }

    // Refresh Dimbreath's public maps after game patches so new dialogue resolves locally.
    // Background checks share a client and can run from any thread.
    public sealed class GameDataUpdateService
    {
        // Six hours limits frequent relaunches to four routine checks a
        // day between patches about six weeks apart.
        private static readonly TimeSpan CheckThrottle = TimeSpan.FromHours(6);

        // Limit the wait for headers so an offline launch or captive portal cannot stall startup.
        // Allow slow 65 MB updates to finish once the response begins.
        private static readonly TimeSpan ResponseHeadersTimeout = TimeSpan.FromSeconds(20);

        // Startup waits here. Stop stalled transfers while allowing steady downloads.
        private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

        private static readonly HttpClient _http = BuildHttpClient();

        private static HttpClient BuildHttpClient()
        {
            var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate };
            var c = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd($"Kaption-GameDataUpdate/{KaptionVersion()}");
            return c;
        }

        private readonly HttpClient _client = _http;
        private readonly string _root = Data.GameDataPaths.Root;

        public GameDataUpdateService() { }

        internal GameDataUpdateService(HttpMessageHandler upstream, string root)
        {
            _client = new HttpClient(upstream);
            _root = root;
        }

        private async Task<HttpResponseMessage> SendForHeadersAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            using (var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                headerCts.CancelAfter(ResponseHeadersTimeout);
                try
                {
                    return await _client.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        headerCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"no answer from upstream for {ResponseHeadersTimeout.TotalSeconds} s");
                }
            }
        }

        private static string KaptionVersion()
        {
            try { return System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0"; }
            catch { return "0"; }
        }

        // Polish is exclusive to DictionarySync.
        // Only public languages belong in the mirror list.
        private static readonly HashSet<string> MirroredDimbreath =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "CHS", "CHT", "DE", "EN", "ES", "FR", "ID", "IT",
                "JP", "KR", "PT", "RU", "TH", "TR", "VI",
            };

        /// <summary>
        /// This decision assigns a single writer per map and tells bootstrap when to wait for the bundle.
        /// ZZZ's upstream string keys cannot resolve numeric dialogue IDs. Only the builder's bundled map can.
        /// </summary>
        public static bool IsUpstreamMirrored(string game, string lang)
        {
            if (string.IsNullOrEmpty(game) || string.IsNullOrEmpty(lang)) return false;

            // Use the wire ID to find desktop.upstreamTextMap.
            return UpstreamMirrorOf(game) is GameDesktop.MirrorGenshin or GameDesktop.MirrorStarRail
                   && MirroredDimbreath.Contains(lang);
        }

        internal static string UpstreamMirrorOf(string game) =>
            GameRegistry.Current.FindByWireId(game.ToLowerInvariant())?.Desktop?.UpstreamTextMap;

        // The Genshin mirror splits each TextMap in two, dialogue in TextMap_Medium; the others ship one file.
        private static bool HasMediumShard(string game) =>
            !string.IsNullOrEmpty(game) && UpstreamMirrorOf(game) == GameDesktop.MirrorGenshin;

        public static (string url, string source) ResolveUpstream(string game, string lang)
        {
            if (!IsUpstreamMirrored(game, lang)) return (null, null);

            switch (UpstreamMirrorOf(game))
            {
                case GameDesktop.MirrorGenshin:
                    return (
                        $"https://gitlab.com/Dimbreath/animegamedata2/-/raw/main/TextMap/TextMap{lang.ToUpperInvariant()}.json",
                        "gitlab:Dimbreath/animegamedata2"
                    );
                case GameDesktop.MirrorStarRail:
                    return (
                        $"https://gitlab.com/Dimbreath/turnbasedgamedata/-/raw/main/TextMap/TextMap{lang.ToUpperInvariant()}.json?inline=false",
                        "gitlab:Dimbreath/turnbasedgamedata"
                    );
                default:
                    return (null, null);
            }
        }

        private sealed record Upstream(string Source, string Url, string DialogueUrl, bool IsFallback);

        private static Upstream GitLab(string game, string lang)
        {
            var (url, source) = ResolveUpstream(game, lang);
            return new Upstream(source, url, HasMediumShard(game) ? url.Replace("/TextMap/TextMap", "/TextMap/TextMap_Medium") : null, false);
        }

        // Use main for the author's GitHub copies. The master branch holds stale data.
        private static Upstream GitHub(string game, string lang)
        {
            string repo = UpstreamMirrorOf(game) == GameDesktop.MirrorGenshin ? "DimbreathBot/AnimeGameData" : "DimbreathBot/TurnBasedGameData";
            string folder = $"https://raw.githubusercontent.com/{repo}/main/TextMap/TextMap";
            string file = $"{lang.ToUpperInvariant()}.json";
            return new Upstream("github:" + repo, folder + file, HasMediumShard(game) ? folder + "_Medium" + file : null, true);
        }

        public async Task<GameDataUpdateResult> CheckAndUpdateAsync(
            string game, string inputLang, string outputLang, CancellationToken ct,
            bool forceCheck = false)
        {
            var result = new GameDataUpdateResult();
            if (string.IsNullOrWhiteSpace(game)) return result;

            if (!string.IsNullOrWhiteSpace(inputLang))
                result.Languages.Add(await CheckOneAsync(game, inputLang, ct, forceCheck).ConfigureAwait(false));

            if (!string.IsNullOrWhiteSpace(outputLang) &&
                !string.Equals(outputLang, inputLang, StringComparison.OrdinalIgnoreCase) &&
                IsUpstreamMirrored(game, outputLang))
            {
                result.Languages.Add(await CheckOneAsync(game, outputLang, ct, forceCheck).ConfigureAwait(false));
            }

            return result;
        }

        private async Task<GameDataUpdateLanguageResult> CheckOneAsync(
            string game, string lang, CancellationToken ct, bool forceCheck)
        {
            var r = new GameDataUpdateLanguageResult { Game = game, Language = lang };

            if (!IsUpstreamMirrored(game, lang))
            {
                r.Outcome = GameDataUpdateOutcome.NotMirrored;
                return r;
            }

            string gameDir = Path.Combine(_root, game);
            string jsonPath = Path.Combine(gameDir, $"TextMap{lang.ToUpperInvariant()}.json");
            string metaPath = Path.Combine(gameDir, $"TextMap{lang.ToUpperInvariant()}.meta.json");
            r.LocalPath = jsonPath;

            try
            {
                Directory.CreateDirectory(gameDir);

                // Without the text its sidecar means nothing: "not modified" would leave the player with no text.
                bool haveText = HasText(jsonPath);
                var sidecar = haveText ? LoadSidecar(metaPath) : null;

                long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (!forceCheck &&
                    sidecar != null &&
                    (sidecar.Merged || !HasMediumShard(game)) &&
                    nowUnix - sidecar.CheckedAtUnix < CheckThrottle.TotalSeconds)
                {
                    r.Outcome = GameDataUpdateOutcome.Throttled;
                    if (Logger.IsDebugEnabled)
                    {
                        Logger.Log.Debug(
                            $"GameDataUpdate: {game}/{lang} throttled " +
                            $"(last checked {(nowUnix - sidecar.CheckedAtUnix) / 60} min ago).");
                    }
                    return r;
                }

                bool updated;
                try
                {
                    updated = await UpdateFromAsync(GitLab(game, lang), game, lang, jsonPath, metaPath, sidecar, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!haveText && IsUpstreamFailure(ex))
                {
                    // Old text beats a second host; no text means no subtitles at all.
                    Logger.Log.Warn($"GameDataUpdate: {game}/{lang} not available from GitLab ({ex.Message}); trying the GitHub copy.");
                    updated = await UpdateFromAsync(GitHub(game, lang), game, lang, jsonPath, metaPath, null, ct).ConfigureAwait(false);
                }

                r.Outcome = updated ? GameDataUpdateOutcome.Updated : GameDataUpdateOutcome.UpToDate;
                return r;
            }
            catch (OperationCanceledException)
            {
                r.Outcome = GameDataUpdateOutcome.Failed;
                r.ErrorMessage = "cancelled";
                return r;
            }
            catch (Exception ex)
            {
                r.Outcome = GameDataUpdateOutcome.Failed;
                r.ErrorMessage = ex.Message;
                r.Error = ex;
                Logger.Log.Warn($"GameDataUpdate: {game}/{lang} check failed, the text on disk stays as it was: {ex.Message}");
                return r;
            }
        }

        // Stage all required files before replacement.
        // A failed transfer must leave the previous text and sidecars intact.
        private async Task<bool> UpdateFromAsync(
            Upstream upstream, string game, string lang, string jsonPath, string metaPath, GameDataMetaSidecar known, CancellationToken ct)
        {
            string gameDir = Path.GetDirectoryName(jsonPath);
            string dialogueMetaPath = Path.Combine(gameDir, $"TextMap_Medium{lang.ToUpperInvariant()}.meta.json");
            string firstTmp = jsonPath + ".tmp", dialogueTmp = jsonPath + ".medium.tmp", mergedTmp = jsonPath + ".combined.tmp";

            Logger.Log.Info($"GameDataUpdate: checking {upstream.Url}");
            try
            {
                var first = await DownloadAsync(upstream.Url, firstTmp, known, ct).ConfigureAwait(false);
                bool firstChanged = first != null && !SameContent(first, known);

                Upstream dialogueFrom = upstream;
                Download dialogue = null;
                GameDataMetaSidecar knownDialogue = null;
                bool dialogueChanged = false;
                if (upstream.DialogueUrl != null)
                {
                    // A new first shard lacks dialogue.
                    // A 304 for the second shard would leave the merged map incomplete.
                    if (!firstChanged && known is { Merged: true }) knownDialogue = LoadSidecar(dialogueMetaPath);
                    try
                    {
                        dialogue = await DownloadAsync(upstream.DialogueUrl, dialogueTmp, knownDialogue, ct).ConfigureAwait(false);
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                    {
                        // The upstream split can change.
                        // Keep checking for dialogue until the merged map carries its marker.
                        if (!upstream.IsFallback)
                        {
                            dialogueFrom = GitHub(game, lang);
                            dialogue = await TryDownloadTableAsync(dialogueFrom.DialogueUrl, dialogueTmp, knownDialogue, ct).ConfigureAwait(false);
                        }
                        if (dialogue == null && knownDialogue == null) Logger.Log.Warn($"GameDataUpdate: no dialogue file for {game}/{lang}, going on without it.");
                    }
                    dialogueChanged = dialogue != null && !SameContent(dialogue, knownDialogue);
                }

                bool changed = firstChanged || dialogueChanged;
                if (changed)
                {
                    string next = mergedTmp;
                    if (dialogueChanged)
                    {
                        Merge(firstChanged ? firstTmp : jsonPath, dialogueTmp, mergedTmp);
                    }
                    else if (upstream.DialogueUrl != null && HasText(jsonPath))
                    {
                        // No dialogue file to be had: keep the dialogue that the old text holds.
                        Merge(jsonPath, firstTmp, mergedTmp);
                    }
                    else
                    {
                        CheckTable(firstTmp);
                        next = firstTmp;
                    }
                    SafeFile.Replace(next, jsonPath);
                    int invalidated = InvalidateDownstreamCaches(gameDir, lang);
                    Logger.Log.Info(
                        $"GameDataUpdate: {Path.GetFileName(jsonPath)} updated from {upstream.Source}, " +
                        $"{new FileInfo(jsonPath).Length:N0} bytes on disk, invalidated {invalidated} cache file(s).");
                }
                else
                {
                    Logger.Log.Info($"GameDataUpdate: {Path.GetFileName(jsonPath)} is up to date.");
                }

                // Save the primary sidecar last so an interruption
                // costs at most another download.
                bool hasDialogue = dialogue != null || knownDialogue != null;
                if (hasDialogue)
                    SaveSidecar(dialogueMetaPath, Describe(dialogueFrom, dialogueFrom.DialogueUrl, dialogue, knownDialogue));
                var sidecar = Describe(upstream, upstream.Url, first, known);
                sidecar.Merged = hasDialogue;
                SaveSidecar(metaPath, sidecar);
                return changed;
            }
            finally
            {
                TryDelete(firstTmp);
                TryDelete(dialogueTmp);
                TryDelete(mergedTmp);
            }
        }

        private sealed record Download(string Sha256, long Size, string Etag, string LastModified);

        private static bool SameContent(Download download, GameDataMetaSidecar known) =>
            string.Equals(download.Sha256, known?.FileSha256, StringComparison.OrdinalIgnoreCase);

        private static GameDataMetaSidecar Describe(Upstream upstream, string url, Download download, GameDataMetaSidecar known)
        {
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (download == null)
            {
                known.CheckedAtUnix = nowUnix;
                return known;
            }

            return new GameDataMetaSidecar
            {
                Source = upstream.Source,
                Url = url,
                Etag = download.Etag,
                LastModifiedHeader = download.LastModified,
                DownloadedAtUnix = nowUnix,
                CheckedAtUnix = nowUnix,
                FileSha256 = download.Sha256,
                FileSize = download.Size,
            };
        }

        // Conditional headers belong to the original host.
        // Never reuse another mirror's ETag or timestamp.
        private async Task<Download> DownloadAsync(string url, string path, GameDataMetaSidecar known, CancellationToken ct)
        {
            if (known?.Url != url) known = null;
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(known?.Etag))
            {
                try
                {
                    request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(known.Etag, isWeak: known.Etag.StartsWith("W/")));
                }
                catch (FormatException) { /* malformed sidecar etag: the content comparison handles it */ }
            }
            if (DateTimeOffset.TryParse(known?.LastModifiedHeader, out var lastModified))
                request.Headers.IfModifiedSince = lastModified;

            using var response = await SendForHeadersAsync(request, ct).ConfigureAwait(false);
            if (known != null && response.StatusCode == HttpStatusCode.NotModified) return null;
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)response.StatusCode} from upstream", null, response.StatusCode);

            long size = 0;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using (var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var buffer = new byte[64 * 1024];
                while (true)
                {
                    int read;
                    stall.CancelAfter(StallTimeout);
                    try
                    {
                        read = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new TimeoutException($"the download sent nothing for {StallTimeout.TotalSeconds} s");
                    }
                    catch (IOException ex)
                    {
                        // Switching hosts cannot remedy disk errors.
                        throw new HttpRequestException("the download was cut off", ex);
                    }
                    stall.CancelAfter(Timeout.InfiniteTimeSpan); // a slow disk is not a silent server
                    if (read == 0) break;
                    sha.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    size += read;
                }
            }
            if (size == 0) throw new InvalidDataException("upstream sent an empty file");

            return new Download(
                Convert.ToHexStringLower(sha.GetHashAndReset()),
                size,
                response.Headers.ETag?.Tag,
                response.Content.Headers.LastModified?.ToString("R"));
        }

        private async Task<Download> TryDownloadTableAsync(string url, string path, GameDataMetaSidecar known, CancellationToken ct)
        {
            try
            {
                var download = await DownloadAsync(url, path, known, ct).ConfigureAwait(false);
                if (download != null) CheckTable(path);
                return download;
            }
            catch (Exception ex) when (IsUpstreamFailure(ex))
            {
                Logger.Log.Info($"GameDataUpdate: {url} not available either: {ex.Message}");
                return null;
            }
        }

        private static bool IsUpstreamFailure(Exception ex) =>
            ex is HttpRequestException or TimeoutException or JsonException or InvalidDataException;

        // The overlay wins on duplicate IDs.
        // Accept both plain strings and Genshin's value wrapper.
        private static void Merge(string basePath, string overPath, string mergedPath)
        {
            var merged = ReadTable(basePath);
            foreach (var (id, text) in ReadTable(overPath)) merged[id] = text;
            using var file = File.Create(mergedPath);
            JsonSerializer.Serialize(file, merged, JsonDefaults.Options);
        }

        private static Dictionary<string, JsonNode> ReadTable(string path)
        {
            using var file = File.OpenRead(path);
            var table = JsonSerializer.Deserialize<Dictionary<string, JsonNode>>(file, JsonDefaults.Options);
            return table != null && table.Keys.Any(IsTextId) ? table : throw NotText(path);
        }

        // Validate the entire table before replacing game text.
        // A truncated file or captive portal can also return HTTP 200.
        private static void CheckTable(string path)
        {
            using var reader = new Utf8StreamJsonReader(File.OpenRead(path));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw NotText(path);

            int depth = 1;
            bool hasText = false;
            while (reader.Read())
            {
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) depth++;
                else if (reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray) depth--;
                else if (depth == 1 && !hasText && reader.TokenType == JsonTokenType.PropertyName) hasText = IsTextId(reader.GetString());
            }
            if (!hasText || depth != 0) throw NotText(path);
        }

        private static bool IsTextId(string key) => ulong.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out _);

        private static InvalidDataException NotText(string path) => new($"{Path.GetFileName(path)} is not a table of game text");

        // Invalidate both directions of paired caches, preserving any source pack DictionarySync just installed.
        // A locked cache, such as one being scanned by antivirus, must not abort the update.
        internal static int InvalidateDownstreamCaches(string gameDir, string lang, bool preserveTargetGisub = false)
        {
            int removed = 0;
            if (!Directory.Exists(gameDir)) return 0;

            string upper = lang.ToUpperInvariant();
            try
            {
                // The joined file of two public languages is plain; the protected ones end in .gisub.
                foreach (var f in Directory.EnumerateFiles(gameDir, "*.gisub").Concat(Directory.EnumerateFiles(gameDir, "TextMap*_TextMap*.json")))
                {
                    string name = Path.GetFileName(f);
                    bool isTargetItself = name.Equals($"TextMap{upper}.gisub", StringComparison.OrdinalIgnoreCase);
                    bool matches =
                        (isTargetItself && !preserveTargetGisub) ||
                        name.IndexOf($"_TextMap{upper}.", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.StartsWith($"TextMap{upper}_", StringComparison.OrdinalIgnoreCase);

                    if (!matches || (!isTargetItself && !Data.GameDataPaths.IsBuiltFromMaps(name))) continue;

                    try
                    {
                        File.Delete(f);
                        removed++;
                    }
                    catch (Exception ex)
                    {
                        Logger.Log.Warn($"GameDataUpdate: could not invalidate stale cache {name}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"GameDataUpdate: cache-sweep error in {gameDir}: {ex.Message}");
            }
            return removed;
        }

        private static GameDataMetaSidecar LoadSidecar(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                return JsonSerializer.Deserialize<GameDataMetaSidecar>(File.ReadAllText(path), JsonDefaults.Options);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"GameDataUpdate: sidecar load failed ({path}): {ex.Message}");
                return null;
            }
        }

        private static void SaveSidecar(string path, GameDataMetaSidecar s)
        {
            try
            {
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(s, JsonDefaults.Indented));
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"GameDataUpdate: sidecar save failed ({path}): {ex.Message}");
            }
        }

        private static bool HasText(string path) => new FileInfo(path) is { Exists: true, Length: > 0 };

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
