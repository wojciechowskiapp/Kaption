// ─────────────────────────────────────────────────────────────────────────────
//  GameDataUpdateService.cs
//  ---------------------------------------------------------------------------
//  Keeps the public game-data `TextMap*.json` files on disk in sync with the
//  upstream mirrors (Dimbreath/animegamedata2 for Genshin, Dimbreath's
//  turnbasedgamedata GitLab for Honkai Star Rail).
//
//  The mirrors carry different language sets and different file-name shapes,
//  so IsUpstreamMirrored and ResolveUpstream are both per-game.
//
//  Zenless Zone Zero has NO runtime mirror here on purpose. Its on-disk
//  TextMapEN.json is minted by the gamedata builder and delivered as
//  the gamedata bundle's `textmap_en` section (GamedataSyncService); the
//  string-keyed file on git.mero.moe is a publish-time build input, not
//  something this service may ever write into a game folder. See
//  IsUpstreamMirrored for the full reasoning.
//
//  Why this exists:
//    Input-side TextMaps (what the OCR reads + what we use to resolve
//    dialogue hashes to English text) arrive from public game-data mirrors,
//    not from our backend. Historically the app downloaded them once on
//    first launch via the "Download Data" button and then never checked
//    again — meaning a user who installed before game patch 6.5 would see
//    6.4-era English strings for anything new that shipped after their
//    install, with no way to refresh short of a full reinstall.
//
//    Output-side TextMaps from the same mirror (DE, ES, FR, etc.) have the
//    same problem. Polish is NOT mirrored, so its upstream is Kaption's own
//    R2 and DictionarySyncService handles that path separately.
//
//  What this service does, per check pass:
//    1. For each (game, lang) pair in scope, locate the sibling
//       `TextMap<Lang>.meta.json` sidecar.
//    2. If the sidecar says we checked within the throttle window
//       (<see cref="CheckThrottle"/>), skip entirely — no network call.
//    3. Otherwise issue a conditional GET with If-None-Match (ETag) +
//       If-Modified-Since (Last-Modified) populated from the sidecar; an
//       unconditional one when the text itself is missing or empty.
//    4. Genshin's text is two files, the second with dialogue. Both download
//       to temp files and merge there; only a whole text replaces the one on
//       disk, then the `.gisub` caches built from it go and the sidecars are
//       saved. A file that is not a table of game text never gets that far.
//       Any failure before that leaves the old text and its sidecars,
//       so the next check tries again.
//    5. Return a `CheckResult` carrying per-lang outcomes so the caller
//       (MainWindow) can decide whether to prompt the user to restart.
//
//  Threading:
//    * All public methods are async and safe from any thread.
//    * The service holds no mutable state.
//
//  Budget awareness:
//    * Conditional GETs against raw.githubusercontent.com cost ~200 bytes of
//      request + either a 304 (empty body) or a full 65 MB payload. At
//      CheckThrottle=6h cadence that's 4 checks/day/user — negligible.
// ─────────────────────────────────────────────────────────────────────────────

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
    /// <summary>Per-language result of an upstream check.</summary>
    public enum GameDataUpdateOutcome
    {
        /// <summary>Sidecar said we checked recently — no network call made.</summary>
        Throttled,
        /// <summary>Conditional GET returned 304 — nothing changed.</summary>
        UpToDate,
        /// <summary>Content was new; downloaded, verified, staged; caller should prompt restart.</summary>
        Updated,
        /// <summary>
        /// Upstream doesn't have this language mirrored (e.g. Polish on
        /// DimbreathBot). Not an error — caller treats as a no-op.
        /// </summary>
        NotMirrored,
        /// <summary>Network / parse / disk error. See <see cref="GameDataUpdateLanguageResult.ErrorMessage"/>.</summary>
        Failed,
    }

    public sealed class GameDataUpdateLanguageResult
    {
        public string Game { get; internal set; }
        public string Language { get; internal set; }
        public GameDataUpdateOutcome Outcome { get; internal set; }
        public string LocalPath { get; internal set; }
        public string ErrorMessage { get; internal set; }
        /// <summary>What stopped a Failed check, so the caller can tell a full disk or no internet.</summary>
        internal Exception Error { get; set; }
    }

    public sealed class GameDataUpdateResult
    {
        public List<GameDataUpdateLanguageResult> Languages { get; } = new List<GameDataUpdateLanguageResult>();

        /// <summary>Convenience: true when at least one language was refreshed during this check.</summary>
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
    /// On-disk shape of <c>TextMap&lt;Lang&gt;.meta.json</c>. Persisted as
    /// JSON for consistency with the rest of the app's config I/O.
    /// Any shape change needs to stay backwards-compatible — a stale sidecar
    /// just means we'll hit upstream once unnecessarily, which is fine.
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
        /// Genshin: the text on disk holds the dialogue file too. Older versions did not write this, so their
        /// text fetches the dialogue file once more.
        /// </summary>
        [JsonPropertyName("merged")]
        public bool Merged { get; set; }
    }

    /// <summary>
    /// Stateless orchestrator. See file header for full behaviour. Construct
    /// per call — no persistent state beyond the HttpClient it shares with
    /// the rest of the process.
    /// </summary>
    public sealed class GameDataUpdateService
    {
        // 6-hour throttle between upstream checks — keeps a user who
        // relaunches frequently from hammering GitHub/GitLab without
        // adding much latency to actual updates (game patches ship every
        // ~6 weeks; a 6-hour delay on picking up a new one is invisible).
        private static readonly TimeSpan CheckThrottle = TimeSpan.FromHours(6);

        // Startup deliberately performs a conditional check on every launch,
        // but an offline network or captive portal must not hold the matcher
        // gate for HttpClient's full download timeout. This deadline covers
        // only the wait for response headers; once a real update starts, the
        // body keeps streaming with the caller's token so slower connections
        // can still finish a large TextMap safely.
        private static readonly TimeSpan ResponseHeadersTimeout = TimeSpan.FromSeconds(20);

        // The body may take any time as long as bytes keep coming. Startup waits for this check, so a connection
        // that goes silent must end.
        private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

        // Same shared HttpClient as elsewhere in the app.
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

        /// <summary>Tests: their own server and their own folder.</summary>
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

        // Languages Dimbreath's GitLab mirrors carry for Genshin and Star Rail.
        // User confirmed via directory listing on 2026-04-15. Polish is
        // deliberately absent — it's Kaption-exclusive and DictionarySyncService
        // owns that path.
        private static readonly HashSet<string> MirroredDimbreath =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "CHS", "CHT", "DE", "EN", "ES", "FR", "ID", "IT",
                "JP", "KR", "PT", "RU", "TH", "TR", "VI",
            };

        /// <summary>
        /// Whether the given (game, lang) pair has an upstream mirror this
        /// service may fetch into
        /// <c>%APPDATA%\Kaption\&lt;Game&gt;\TextMap&lt;LANG&gt;.json</c>.
        /// Polish and any future Kaption-exclusive translation return false —
        /// they are handled by <see cref="DictionarySyncService"/>, not here.
        ///
        /// <para>This is the single routing predicate for "where does this
        /// game's on-disk TextMap come from", and three call sites depend on
        /// exactly that meaning: <see cref="ResolveUpstream"/> (returns null
        /// when it is false, making <c>CheckOneAsync</c> a no-op),
        /// <c>GameDataBootstrapService</c> step 1 (must not hard-fail on a
        /// missing input TextMap that the gamedata bundle is going to supply),
        /// and <c>GamedataSyncService</c>'s <c>textmap_en</c> section (which
        /// must be the ONLY writer of TextMapEN.json for the games that carry
        /// it).</para>
        ///
        /// <para><b>ZZZ returns false for every language, deliberately.</b>
        /// ZenlessData does mirror 13 TextMaps, but they are keyed by
        /// human-readable strings ("Main_Chat_Chapter01_3000024_01") while the
        /// desktop reads <c>dialog_graph.h</c> as a <c>ulong</c>. Kaption's ZZZ
        /// id space is therefore synthetic — minted by
        /// the gamedata builder and delivered in the bundle's
        /// <c>textmap_en</c> section — so a string-keyed upstream file dropped
        /// into that folder would resolve zero hashes while looking perfectly
        /// healthy. The upstream ZZZ TextMap is a BUILD INPUT
        /// (the private publishing tools
        /// and the gamedata publish script
        /// both pull it from Gitea at publish time), never a runtime
        /// download.</para>
        ///
        /// <para>Which mirror a game has is its manifest's
        /// <c>desktop.upstreamTextMap</c>. An unregistered game returns false,
        /// which matches what <see cref="ResolveUpstream"/> already did for it.</para>
        /// </summary>
        public static bool IsUpstreamMirrored(string game, string lang)
        {
            if (string.IsNullOrEmpty(game) || string.IsNullOrEmpty(lang)) return false;

            // The manifest's desktop.upstreamTextMap ("none" for ZZZ, see above); matched on the wire id only.
            return UpstreamMirrorOf(game) is GameDesktop.MirrorGenshin or GameDesktop.MirrorStarRail
                   && MirroredDimbreath.Contains(lang);
        }

        internal static string UpstreamMirrorOf(string game) =>
            GameRegistry.Current.FindByWireId(game.ToLowerInvariant())?.Desktop?.UpstreamTextMap;

        // The Genshin mirror splits each TextMap in two, dialogue in TextMap_Medium; the others ship one file.
        private static bool HasMediumShard(string game) =>
            !string.IsNullOrEmpty(game) && UpstreamMirrorOf(game) == GameDesktop.MirrorGenshin;

        /// <summary>
        /// Resolve the upstream URL + source label for (game, lang).
        /// Returns null when no upstream mirror is known — PL on DimbreathBot,
        /// or any ZZZ language (see <see cref="IsUpstreamMirrored"/>). Callers
        /// skip the pair.
        /// </summary>
        public static (string url, string source) ResolveUpstream(string game, string lang)
        {
            if (!IsUpstreamMirrored(game, lang)) return (null, null);

            // Keep the URL shapes in one place so this auto-check path and any
            // manual re-download path someone adds later cannot drift.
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
                    // Unreachable for ZZZ: IsUpstreamMirrored already returned
                    // false. There is no ZZZ arm on purpose — one would hand a
                    // string-keyed TextMap to a numeric-keyed graph. If you
                    // need the Gitea raw URL, it belongs in the publish
                    // tooling, which is where the two callers that legitimately
                    // want it already keep it.
                    return (null, null);
            }
        }

        /// <summary>Where one language's text comes from. <c>DialogueUrl</c> is null when the text is one file.</summary>
        private sealed record Upstream(string Source, string Url, string DialogueUrl, bool IsFallback);

        private static Upstream GitLab(string game, string lang)
        {
            var (url, source) = ResolveUpstream(game, lang);
            return new Upstream(source, url, HasMediumShard(game) ? url.Replace("/TextMap/TextMap", "/TextMap/TextMap_Medium") : null, false);
        }

        // The same author's GitHub copies, byte-identical when checked on 2026-12-22. Their `master` branch is an
        // old copy; `main` is the current one.
        private static Upstream GitHub(string game, string lang)
        {
            string repo = UpstreamMirrorOf(game) == GameDesktop.MirrorGenshin ? "DimbreathBot/AnimeGameData" : "DimbreathBot/TurnBasedGameData";
            string folder = $"https://raw.githubusercontent.com/{repo}/main/TextMap/TextMap";
            string file = $"{lang.ToUpperInvariant()}.json";
            return new Upstream("github:" + repo, folder + file, HasMediumShard(game) ? folder + "_Medium" + file : null, true);
        }

        /// <summary>
        /// Check + (if needed) refresh the public TextMaps for the user's
        /// currently configured (game, input, output) triple.
        /// </summary>
        public async Task<GameDataUpdateResult> CheckAndUpdateAsync(
            string game, string inputLang, string outputLang, CancellationToken ct,
            bool forceCheck = false)
        {
            var result = new GameDataUpdateResult();
            if (string.IsNullOrWhiteSpace(game)) return result;

            // Input language — checked whenever a mirror is the authoritative
            // source for it, because the PaddleOCR recognizer + hash-resolution
            // chain needs that mirror's canonical TextMap. CheckOneAsync
            // no-ops (NotMirrored) for a game whose TextMap comes from the
            // gamedata bundle instead, so there is exactly one writer per file.
            if (!string.IsNullOrWhiteSpace(inputLang))
                result.Languages.Add(await CheckOneAsync(game, inputLang, ct, forceCheck).ConfigureAwait(false));

            // Output language — check only when the mirror covers it. If
            // it doesn't (e.g. Polish), DictionarySyncService is the
            // authoritative update path. Avoid duplicating work.
            if (!string.IsNullOrWhiteSpace(outputLang) &&
                !string.Equals(outputLang, inputLang, StringComparison.OrdinalIgnoreCase) &&
                IsUpstreamMirrored(game, outputLang))
            {
                result.Languages.Add(await CheckOneAsync(game, outputLang, ct, forceCheck).ConfigureAwait(false));
            }

            return result;
        }

        // ────────────────────────────────────────────────────────────────────
        //  Per-file pipeline
        // ────────────────────────────────────────────────────────────────────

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

        /// <summary>
        /// Brings the text on disk up to date from one upstream. True when it changed. Throws when any file it needs
        /// did not arrive whole; the text and both sidecars are then untouched.
        /// </summary>
        /// <param name="known">The text's sidecar, or null when there is no text on disk.</param>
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
                    // A new first file holds no dialogue, so "not modified" is no use then: ask for the whole file.
                    if (!firstChanged && known is { Merged: true }) knownDialogue = LoadSidecar(dialogueMetaPath);
                    try
                    {
                        dialogue = await DownloadAsync(upstream.DialogueUrl, dialogueTmp, knownDialogue, ct).ConfigureAwait(false);
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                    {
                        // Upstream has changed how it splits the files before. The text then starts, or goes on, with the
                        // first file and without the mark, so each check looks for the dialogue again.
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
                    File.Move(next, jsonPath, overwrite: true);
                    int invalidated = InvalidateDownstreamCaches(gameDir, lang);
                    Logger.Log.Info(
                        $"GameDataUpdate: {Path.GetFileName(jsonPath)} updated from {upstream.Source}, " +
                        $"{new FileInfo(jsonPath).Length:N0} bytes on disk, invalidated {invalidated} cache file(s).");
                }
                else
                {
                    Logger.Log.Info($"GameDataUpdate: {Path.GetFileName(jsonPath)} is up to date.");
                }

                // Last, and the text's own sidecar after the dialogue one: a crash before this only costs another download.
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

        /// <summary>The sidecar after a finished check; <paramref name="download"/> is null when the server said "not modified".</summary>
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

        /// <summary>
        /// Streams one file to <paramref name="path"/>. Null when the server says it is still the one
        /// <paramref name="known"/> describes. The request is unconditional without <paramref name="known"/>, and when
        /// that came from another address: one host's tag or date means nothing to the other.
        /// </summary>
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
                        // Told apart from a disk error, which another host would not fix.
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

        /// <summary>One more host asked for a file Kaption can go on without: null when it has no readable or no newer one.</summary>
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

        /// <summary>The host did not give a usable file; a disk error is not one of these.</summary>
        private static bool IsUpstreamFailure(Exception ex) =>
            ex is HttpRequestException or TimeoutException or JsonException or InvalidDataException;

        /// <summary>
        /// Writes the union of two files to <paramref name="mergedPath"/>; <paramref name="overPath"/> wins where they
        /// share an id. JsonNode values take Genshin's {"value": ...} wrapper and plain strings alike.
        /// </summary>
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

        /// <summary>
        /// Throws unless the whole file is JSON with text ids at its top level: a sign-in page, an error message or a
        /// file that ends early must not replace the text. Reads token by token, so the table is never held in memory.
        /// </summary>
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

        // ────────────────────────────────────────────────────────────────────
        //  Cache invalidation
        // ────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Delete every cached `.gisub` that could have been built from a
        /// now-stale <c>TextMap&lt;Lang&gt;.json</c> or TextMap&lt;Lang&gt;.gisub.
        /// Specifically:
        ///   * <c>TextMap&lt;Lang&gt;.gisub</c>            — encrypted sibling (only for the EN-update path; DictionarySync explicitly excludes the just-installed target)
        ///   * <c>TextMap&lt;*&gt;_TextMap&lt;Lang&gt;.*.gisub</c> — paired matcher cache
        ///   * <c>TextMap&lt;Lang&gt;_TextMap&lt;*&gt;.*.gisub</c> — reverse paired cache
        ///   * <c>*.gsmx.gisub</c>                          — serialized matcher index
        /// Logs a warning but doesn't throw on individual file failures — we
        /// want the service to complete even if one cache file is locked by
        /// an antivirus scanner.
        ///
        /// Promoted from `private` to `internal` so
        /// DictionarySyncService can reuse the same sweep after installing
        /// a fresh translation pack — without this, a new pack left the
        /// pre-serialized matcher index (.gsmx.gisub) pointing at the
        /// previous pack's content, and FindClosestMatch silently returned
        /// empty for every lookup. HOT CACHE still worked because it
        /// consults contentDict directly, which masked the bug until a
        /// user tried text not in the dialogue-graph chain.
        ///
        /// <paramref name="preserveTargetGisub"/> is set to <c>true</c> by
        /// DictionarySync so this sweep doesn't delete the TextMap<Lang>.gisub
        /// the caller just wrote to disk.
        /// </summary>
        internal static int InvalidateDownstreamCaches(string gameDir, string lang, bool preserveTargetGisub = false)
        {
            int removed = 0;
            if (!Directory.Exists(gameDir)) return 0;

            string upper = lang.ToUpperInvariant();
            try
            {
                foreach (var f in Directory.EnumerateFiles(gameDir, "*.gisub"))
                {
                    string name = Path.GetFileName(f);
                    bool isTargetItself = name.Equals($"TextMap{upper}.gisub", StringComparison.OrdinalIgnoreCase);
                    bool matches =
                        (isTargetItself && !preserveTargetGisub) ||
                        name.IndexOf($"_TextMap{upper}.", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.StartsWith($"TextMap{upper}_", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".gsmx.gisub", StringComparison.OrdinalIgnoreCase);

                    if (!matches) continue;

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

        // ────────────────────────────────────────────────────────────────────
        //  Sidecar I/O
        // ────────────────────────────────────────────────────────────────────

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
            catch (IOException) { /* benign */ }
            catch (UnauthorizedAccessException) { /* benign */ }
        }
    }
}
