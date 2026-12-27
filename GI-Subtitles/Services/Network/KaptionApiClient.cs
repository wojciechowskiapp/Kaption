using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Config;

namespace GI_Subtitles.Services.Network
{
    // ═══════════════════════════════════════════════════════════════════════
    //  Exceptions
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>Base exception for all Kaption API failures.</summary>
    public class ApiException : Exception
    {
        public ApiException(string message) : base(message) { }
        public ApiException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>The server refused the request because the session is expired, revoked, or invalid (HTTP 401).</summary>
    public sealed class UnauthorizedException : ApiException
    {
        public UnauthorizedException(string message) : base(message) { }
    }

    /// <summary>
    /// The server recognised the session but refused the action (HTTP 403).
    /// This is NOT a re-login trigger — it means "your tier doesn't cover
    /// this" or "your IP isn't on the admin allowlist". Callers must surface
    /// a distinct message ("upgrade required", "forbidden") instead of
    /// launching the sign-in flow.
    /// </summary>
    public sealed class ForbiddenException : ApiException
    {
        public ForbiddenException(string message) : base(message) { }
    }


    /// <summary>We couldn't reach the API (DNS, connection refused, timeout, TLS failure).</summary>
    public sealed class ApiUnavailableException : ApiException
    {
        public ApiUnavailableException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// Server returned a structured error response (400, 409, 422, 5xx with JSON body).
    /// <see cref="Error"/> carries the parsed payload; <see cref="StatusCode"/> the HTTP code.
    /// </summary>
    public sealed class ApiValidationException : ApiException
    {
        public HttpStatusCode StatusCode { get; }
        public ApiError Error { get; }

        public ApiValidationException(HttpStatusCode statusCode, ApiError error)
            : base(error?.Describe() ?? $"HTTP {(int)statusCode}")
        {
            StatusCode = statusCode;
            Error = error;
        }
    }

    /// <summary>
    /// The file-protection key endpoint reported the device is unknown
    /// (HTTP 404). The desktop should drop to LoginWindow and re-activate.
    /// </summary>
    public sealed class FileProtectionKeyUnavailableException : ApiException
    {
        public FileProtectionKeyUnavailableException(string message) : base(message) { }
    }

    /// <summary>
    /// The server reported that the device's pinned scheme version has been
    /// retired (HTTP 410). The desktop must re-key (purge cache, fetch new
    /// secret + scheme). Reserved for a future scheme rotation; not exercised
    /// in v1.
    /// </summary>
    public sealed class SchemeRetiredException : ApiException
    {
        public SchemeRetiredException(string message) : base(message) { }
    }

    /// <summary>
    /// Caller exceeded the per-device rate limit (HTTP 429). Wait
    /// <see cref="RetryAfter"/> and try again.
    /// </summary>
    public sealed class RateLimitedException : ApiException
    {
        public TimeSpan RetryAfter { get; }
        public RateLimitedException(TimeSpan retryAfter)
            : base($"Rate-limited; retry after {retryAfter.TotalSeconds:N0} s")
        {
            RetryAfter = retryAfter;
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  Client
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Typed HttpClient wrapper for the Kaption backend.
    ///
    /// Two shared HttpClient instances (static, process-wide):
    ///   * <see cref="_sharedHttpClient"/> — short-timeout (30 s) for API calls.
    ///   * <see cref="_downloadHttpClient"/> — infinite timeout for large-file streaming.
    ///
    /// Rationale: HttpClient.Timeout applies to the whole request-response cycle
    /// including stream reads. A 67 MB dictionary download on a slow connection
    /// would trip the 30-second limit. Separate client for downloads, cancellation
    /// via CancellationToken only.
    /// </summary>
    public sealed partial class KaptionApiClient
    {
        // ── File-protection policy ────────────────────────────────────────
        // Bounds the client trusts on the server-returned pbkdf2_iterations.
        // Below the minimum, derivation is too cheap (cracking is feasible
        // against a leaked .gisub on a stolen device). Above the maximum,
        // a hostile or misconfigured backend could ask the client for a
        // multi-hour KDF and freeze startup. 100k is the current value;
        // these bounds give the server a 10x rotation envelope before a
        // client-side update is needed.
        public const int MinPbkdf2Iterations = 50_000;
        public const int MaxPbkdf2Iterations = 500_000;
        public const int FileProtectionSchemeVersion = 1;

        // Shared by all API calls — matches MainWindow's existing _sharedHttpClient pattern.
        private static readonly HttpClient _sharedHttpClient = CreateHttpClient(TimeSpan.FromSeconds(30));
        private static readonly HttpClient _downloadHttpClient = CreateHttpClient(Timeout.InfiniteTimeSpan);


        private readonly string _baseUrl;

        /// <summary>
        /// Create a client pointed at the configured API base URL
        /// (Config key <c>ApiUrl</c>, default <c>https://api.kaption.one</c>).
        /// </summary>
        public KaptionApiClient()
        {
            _baseUrl = (Config.Get("ApiUrl", "https://api.kaption.one") ?? "https://api.kaption.one")
                .TrimEnd('/');
        }

        /// <summary>Exposed for tests / alternate environments.</summary>
        public KaptionApiClient(string baseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new ArgumentException("baseUrl must be non-empty", nameof(baseUrl));
            _baseUrl = baseUrl.TrimEnd('/');
        }

        private static HttpClient CreateHttpClient(TimeSpan timeout)
        {
            // Net8 migration (2026-04-23): swapped HttpClientHandler for
            // SocketsHttpHandler — the modern cross-platform handler that's
            // the default on net8 anyway, but configuring it explicitly lets
            // us opt in to features HttpClientHandler hides:
            //
            //   * PooledConnectionLifetime: forces connection + DNS refresh
            //     every 5 min. Our API endpoint is Cloudflare-fronted; CF
            //     edge IPs do rotate, and the classic HttpClient DNS-pinning
            //     bug means stale connections can dig into a single edge for
            //     hours. 5-min lifetime caps the blast radius of any edge
            //     reshuffling without making every request pay the handshake
            //     cost.
            //   * EnableMultipleHttp2Connections: allows parallel H2 streams
            //     across connections when one fills up. Matters for the
            //     download handler where we hit R2 hard during sync.
            //   * AutomaticDecompression: GZip + Deflate + Brotli (Brotli
            //     added in net6 SocketsHttpHandler; our API + R2 edge both
            //     negotiate it).
            //
            // IHttpClientFactory is NOT applied — it's a DI-container shape
            // that adds complexity without benefit for a non-DI WPF app.
            // The existing static-singleton HttpClient pattern is correct
            // and already avoids socket exhaustion. IHttpClientFactory's
            // real win (SocketsHttpHandler + PooledConnectionLifetime) is
            // what we're doing here directly.
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression =
                    DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                EnableMultipleHttp2Connections = true,
            };
            var client = new HttpClient(handler) { Timeout = timeout };

            var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0";
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"Kaption/{version}");
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            return client;
        }

        // ───────────────────────────────────────────────────────────────────
        //  Public endpoints
        // ───────────────────────────────────────────────────────────────────

        /// <summary>
        /// POST /api/license/activate — exchange a short-lived device_activation_jwt
        /// (from the loopback listener) for a long-lived device_session_jwt.
        /// </summary>
        public Task<ActivateResponse> ActivateAsync(
            string deviceActivationJwt,
            MachineFingerprintPayload fingerprint,
            string deviceName,
            CancellationToken ct)
        {
            var body = new ActivateRequest(deviceActivationJwt, fingerprint, deviceName);
            return PostJsonAsync<ActivateResponse>("/api/license/activate", body, authToken: null, ct);
        }

        /// <summary>
        /// POST /api/license/heartbeat — keep the session alive and refresh expiry.
        /// Throws <see cref="UnauthorizedException"/> when the session is revoked
        /// or expired.
        ///
        /// <paramref name="activeSeconds"/> carries the cumulative
        /// OCR-active seconds since the previous successful heartbeat. Used by
        /// the referral system to credit the user's referrer with bonus-days for
        /// real usage, not just signup. Pass <c>null</c> (or 0) when OCR hasn't
        /// run since the last tick — the field is only included on the wire when
        /// &gt;0. Server clamps at 3600.
        ///
        /// <paramref name="usage"/> goes with the first transport attempt only: a retry follows an attempt the server
        /// may have stored, and the counts would be counted twice.
        /// </summary>
        /// <param name="usageMayHaveLeft">
        /// True once the request with <paramref name="usage"/> is made, false again when it never had a connection.
        /// </param>
        public async Task<HeartbeatResponse> HeartbeatAsync(
            string sessionJwt, CancellationToken ct, int? activeSeconds = null, UsagePayload usage = null, Action<bool> usageMayHaveLeft = null)
        {
            if (string.IsNullOrEmpty(sessionJwt))
                throw new ArgumentException("sessionJwt required", nameof(sessionJwt));

            // Defensive clamp: the server does its own, but an over-large local
            // value usually means the accumulator wasn't reset on a prior
            // heartbeat — surface that before shipping absurd totals upstream.
            int? body = null;
            if (activeSeconds.HasValue && activeSeconds.Value > 0)
            {
                int s = activeSeconds.Value;
                if (s > 3600) s = 3600;
                body = s;
            }

            string retry = Json(body.HasValue ? new HeartbeatRequest(body) : null);
            string first = usage == null ? retry : Json(new HeartbeatRequest(body, usage));
            string url = ResolveUrl("/api/license/heartbeat");
            int attempts = 0;
            var answer = await SendAndParseAsync<HeartbeatResponse>(
                () =>
                {
                    if (attempts++ > 0) return PostRequest(url, retry, sessionJwt);
                    usageMayHaveLeft?.Invoke(true);
                    return PostRequest(url, first, sessionJwt);
                }, ct,
                onNetworkError: error => { if (attempts == 1 && NeverConnected(error)) usageMayHaveLeft?.Invoke(false); }).ConfigureAwait(false);
            if (answer != null) answer.AnsweredFirstAttempt = attempts == 1;
            return answer;
        }

        /// <summary>
        /// GET /api/license/files?game=&amp;lang= — list dictionary files available
        /// to the current user's tier. Backend wraps the array in
        /// <c>{"items":[...]}</c>; we unwrap so callers get a bare list.
        /// </summary>
        public async Task<IReadOnlyList<FileMetadata>> GetFilesAsync(
            string sessionJwt, string game, string language, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(sessionJwt))
                throw new ArgumentException("sessionJwt required", nameof(sessionJwt));

            string url = $"/api/license/files?game={Uri.EscapeDataString(game ?? string.Empty)}&lang={Uri.EscapeDataString(language ?? string.Empty)}";
            var envelope = await GetJsonAsync<ApiListEnvelope<FileMetadata>>(url, sessionJwt, ct)
                .ConfigureAwait(false);
            return envelope?.Items ?? Array.Empty<FileMetadata>();
        }

        /// <summary>
        /// POST /api/app/file-protection-key — fetch (or refresh) the
        /// per-device 32-byte secret used to derive AES + HMAC keys for
        /// locally-cached <c>.gisub</c> translation packs.
        ///
        /// Auth: device-session JWT (Bearer). The server stamps the row
        /// keyed by the activation id encoded in the JWT.
        ///
        /// Idempotent on the server: read-or-create per device — repeated
        /// calls within the TTL return the same secret. Rate-limited at
        /// 6 calls per 10 minutes per device.
        ///
        /// Throws:
        ///   * <see cref="UnauthorizedException"/> — session expired / revoked.
        ///   * <see cref="FileProtectionKeyUnavailableException"/> — device row missing (404).
        ///   * <see cref="ForbiddenException"/> — device explicitly revoked (403).
        ///   * <see cref="SchemeRetiredException"/> — server retired this scheme (410).
        ///   * <see cref="RateLimitedException"/> — 429; <c>Retry-After</c> in seconds.
        ///   * <see cref="InvalidDataException"/> — malformed body (wrong length, etc.).
        ///   * <see cref="ApiUnavailableException"/> — network failure after retries.
        ///
        /// CRITICAL: callers must NEVER log the raw <c>device_secret_b64</c>
        /// returned in the response. Use the
        /// <c>"deviceSecret: &lt;redacted, len={N}&gt;"</c> pattern.
        /// </summary>
        public async Task<FileProtectionKeyResponse> FetchFileProtectionKeyAsync(
            string deviceSessionJwt,
            CancellationToken ct)
        {
            if (string.IsNullOrEmpty(deviceSessionJwt))
                throw new ArgumentException("deviceSessionJwt required", nameof(deviceSessionJwt));

            FileProtectionKeyResponse body;
            try
            {
                body = await PostJsonAsync<FileProtectionKeyResponse>(
                    "/api/app/file-protection-key",
                    body: null,
                    authToken: deviceSessionJwt,
                    ct).ConfigureAwait(false);
            }
            catch (ApiValidationException ex)
            {
                int status = (int)ex.StatusCode;
                if (status == 404)
                    throw new FileProtectionKeyUnavailableException("Device not registered with the server");
                if (status == 410)
                    throw new SchemeRetiredException("Server retired this file-protection scheme");
                if (status == 429)
                {
                    // The server's Retry-After header is consumed inside
                    // SendAndParseAsync's exception path — we don't have
                    // direct access to it here. 60 s matches the endpoint's
                    // 10 min / 6 calls window in the worst case.
                    throw new RateLimitedException(TimeSpan.FromSeconds(60));
                }
                throw;
            }

            ValidateFileProtectionKeyResponse(body);
            return body;
        }

        // Defends the desktop against a hostile or misconfigured backend.
        private static void ValidateFileProtectionKeyResponse(FileProtectionKeyResponse b)
        {
            if (b == null) throw new InvalidDataException("file-protection-key: null response");
            if (b.Version != FileProtectionSchemeVersion)
                throw new InvalidDataException(
                    $"file-protection-key: unknown scheme version {b.Version}");
            if (b.PbkdfIterations < MinPbkdf2Iterations || b.PbkdfIterations > MaxPbkdf2Iterations)
                throw new InvalidDataException(
                    $"file-protection-key: pbkdf2 iterations {b.PbkdfIterations} " +
                    $"out of safe range [{MinPbkdf2Iterations}, {MaxPbkdf2Iterations}]");
            if (string.IsNullOrEmpty(b.DeviceSecretB64))
                throw new InvalidDataException("file-protection-key: empty device secret");
            byte[] decoded;
            try
            {
                decoded = DecodeBase64Url(b.DeviceSecretB64);
            }
            catch (FormatException)
            {
                throw new InvalidDataException("file-protection-key: device secret is not valid base64url");
            }
            if (decoded.Length != 32)
                throw new InvalidDataException(
                    $"file-protection-key: device secret wrong length ({decoded.Length}, expected 32)");
        }

        /// <summary>
        /// Decode unpadded base64url (RFC 4648 §5) — the wire format used by
        /// the file-protection-key endpoint. Standard <see cref="Convert"/>
        /// only accepts canonical base64, so we translate first.
        /// </summary>
        public static byte[] DecodeBase64Url(string input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            string s = input.Replace('-', '+').Replace('_', '/');
            switch (s.Length % 4)
            {
                case 2: s += "=="; break;
                case 3: s += "="; break;
            }
            return Convert.FromBase64String(s);
        }

        /// <summary>
        /// GET /api/announcements/active — active admin broadcast banners.
        /// Public endpoint (no Authorization required). The backend tier-filters
        /// by the Cookie-based session; desktop callers receive the
        /// <c>free_beta</c> view, which is the intended baseline for "announce
        /// to everyone". Narrower per-tier targeting on the desktop is a
        /// follow-up that needs backend support for Bearer-based tier lookup.
        /// </summary>
        public async Task<IReadOnlyList<AnnouncementPublic>> GetAnnouncementsAsync(CancellationToken ct)
        {
            var envelope = await GetJsonAsync<ApiListEnvelope<AnnouncementPublic>>(
                "/api/announcements/active", authToken: null, ct).ConfigureAwait(false);
            return envelope?.Items ?? Array.Empty<AnnouncementPublic>();
        }

        /// <summary>
        /// GET /api/app/guess/standing?game= — the player's place on this month's guess boards, for the ranking notice.
        /// Every failure is logged at Info and thrown to the caller (GuessStandingPoller), which backs off. A 401 here
        /// never reaches the licence: a cosmetic feature must not end the session. <paramref name="fixtureUrl"/>
        /// (Debug builds only) replaces the endpoint and is called without the session. <paramref name="since"/> (an ISO
        /// time or "0") asks for each watched board's place after the last score when that score is newer.
        /// </summary>
        public async Task<Services.Guess.GuessStanding> GetGuessStandingAsync(string sessionJwt, string game, CancellationToken ct,
                                                                             string fixtureUrl = null, string since = null)
        {
            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(game)) parts.Add("game=" + Uri.EscapeDataString(game.Trim().ToLowerInvariant()));
            if (!string.IsNullOrWhiteSpace(since)) parts.Add("since=" + Uri.EscapeDataString(since.Trim()));
            string query = string.Join("&", parts);
            string url;
            string token;
            if (!string.IsNullOrEmpty(fixtureUrl))
            {
                url = query.Length == 0 ? fixtureUrl : fixtureUrl + (fixtureUrl.Contains('?') ? "&" : "?") + query;
                token = null;
            }
            else
            {
                if (string.IsNullOrEmpty(sessionJwt))
                    throw new ArgumentException("sessionJwt required", nameof(sessionJwt));
                url = "/api/app/guess/standing" + (query.Length == 0 ? string.Empty : "?" + query);
                token = sessionJwt;
            }
            var root = await GetJsonAsync<JsonElement>(url, token, ct, quiet: true).ConfigureAwait(false);
            return Services.Guess.GuessStanding.Parse(root);
        }

        /// <summary>
        /// POST /api/feedback — ship a one-off note to the developer. Backend
        /// rate-limits at 5 per IP per day, persists to D1, optionally
        /// notifies the operator via Discord webhook. The message is trimmed
        /// server-side; 1..2000 chars after trim. We also do a client-side
        /// trim + length check before calling so the user sees validation
        /// errors without a round trip.
        ///
        /// Bearer auth (device_session JWT) is accepted in addition to the
        /// cookie path used by the website, so the desktop doesn't need a
        /// separate cookie jar.
        /// </summary>
        public async Task<FeedbackResponse> SendFeedbackAsync(
            string sessionJwt,
            string message,
            string clientVersion,
            CancellationToken ct)
        {
            if (string.IsNullOrEmpty(sessionJwt))
                throw new ArgumentException("sessionJwt required", nameof(sessionJwt));
            if (string.IsNullOrWhiteSpace(message))
                throw new ArgumentException("message required", nameof(message));

            var body = new FeedbackRequest(message.Trim(), clientVersion);
            var resp = await PostJsonAsync<FeedbackResponse>(
                "/api/feedback", body, sessionJwt, ct).ConfigureAwait(false);
            return resp ?? new FeedbackResponse { Ok = false };
        }

        // ───────────────────────────────────────────────────────────────────
        //  Referrals
        // ───────────────────────────────────────────────────────────────────

        /// <summary>
        /// POST /api/referrals/ensure-code — idempotent create-or-return of the
        /// user's referral code. Safe to call on every dialog open; the server
        /// generates a code on first call and returns the existing one on every
        /// subsequent call. Same envelope as GET /api/referrals/me (the referrals page reads that one).
        /// </summary>
        public Task<ReferralMeResponse> EnsureReferralCodeAsync(string sessionJwt, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(sessionJwt))
                throw new ArgumentException("sessionJwt required", nameof(sessionJwt));
            return PostJsonAsync<ReferralMeResponse>("/api/referrals/ensure-code", body: null, authToken: sessionJwt, ct);
        }

        /// <summary>
        /// POST /api/referrals/attribute — attach a referrer to the current
        /// user. The server enforces:
        ///   - user is within 7 days of signup (older → 400)
        ///   - code exists (unknown → 400)
        ///   - not self-referral (→ 403)
        ///   - not already attributed (→ 409)
        /// Each of those surfaces as an <see cref="ApiValidationException"/>
        /// with a typed <see cref="ApiError"/> so the UI can show the right
        /// message. Success returns normally.
        /// </summary>
        public async Task AttributeReferralAsync(string sessionJwt, string code, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(sessionJwt))
                throw new ArgumentException("sessionJwt required", nameof(sessionJwt));
            if (string.IsNullOrWhiteSpace(code))
                throw new ArgumentException("code required", nameof(code));

            var body = new AttributeReferralRequest(code.Trim().ToUpperInvariant());
            // Using an object return type because the server only ships
            // {"ok":true} on success — we don't need to parse it, just the
            // absence of an exception means the attribution landed.
            await PostJsonAsync<object>("/api/referrals/attribute", body, sessionJwt, ct)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// POST /api/referrals/rewards/{id}/claim — submit a reward for manual
        /// review. Delivery method is one of <c>paypal</c> / <c>amazon_gc</c> /
        /// <c>hoyolab_uid</c>; <paramref name="contactInfo"/> holds whatever the
        /// chosen method needs (email, or "UID / Region"). Callers are
        /// responsible for client-side validation — the server validates too,
        /// but a bad format here costs a round-trip.
        /// </summary>
        public async Task<ReferralReward> ClaimReferralRewardAsync(
            string sessionJwt,
            string rewardId,
            string deliveryMethod,
            ClaimContactInfo contactInfo,
            CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(sessionJwt))
                throw new ArgumentException("sessionJwt required", nameof(sessionJwt));
            if (string.IsNullOrWhiteSpace(rewardId))
                throw new ArgumentException("rewardId required", nameof(rewardId));
            if (string.IsNullOrWhiteSpace(deliveryMethod))
                throw new ArgumentException("deliveryMethod required", nameof(deliveryMethod));
            ArgumentNullException.ThrowIfNull(contactInfo);

            var body = new ClaimReferralRewardRequest(deliveryMethod, contactInfo);
            string path = $"/api/referrals/rewards/{Uri.EscapeDataString(rewardId)}/claim";

            var resp = await PostJsonAsync<ClaimReferralRewardResponse>(path, body, sessionJwt, ct)
                .ConfigureAwait(false);
            return resp?.Reward;
        }

        /// <summary>
        /// GET /api/license/gamedata?game= — list gamedata bundles available to
        /// the current user's tier. Gamedata bundles carry the DialogGraph /
        /// NpcNames / QuestInfo / HashToDialogs / TalkIndex used by the
        /// dialogue prediction engine. One per (game, version); no language
        /// dimension because the bundle references hash IDs, not text.
        ///
        /// <paramref name="pairFileVersionId"/> is the translation pack this
        /// client installed; the server then answers with that pack's paired
        /// bundle, so a release promoted between the two syncs can't mix
        /// versions. Older servers ignore it.
        /// </summary>
        public async Task<IReadOnlyList<GamedataMetadata>> GetGamedataAsync(
            string sessionJwt, string game, CancellationToken ct, string pairFileVersionId = null)
        {
            if (string.IsNullOrEmpty(sessionJwt))
                throw new ArgumentException("sessionJwt required", nameof(sessionJwt));

            string url = BuildGamedataListUrl(game, pairFileVersionId);
            var envelope = await GetJsonAsync<ApiListEnvelope<GamedataMetadata>>(url, sessionJwt, ct)
                .ConfigureAwait(false);
            return envelope?.Items ?? Array.Empty<GamedataMetadata>();
        }

        /// <summary>Relative URL for <see cref="GetGamedataAsync"/>; <c>pair</c> only when known.</summary>
        internal static string BuildGamedataListUrl(string game, string pairFileVersionId)
        {
            string url = $"/api/license/gamedata?game={Uri.EscapeDataString(game ?? string.Empty)}";
            if (!string.IsNullOrWhiteSpace(pairFileVersionId))
                url += $"&pair={Uri.EscapeDataString(pairFileVersionId)}";
            return url;
        }

        /// <summary>
        /// GET /api/license/download/&lt;id&gt; — stream an encrypted .gisub file to
        /// <paramref name="destinationPath"/>. Reports byte-level progress via
        /// <paramref name="progress"/> (0.0..1.0). Verifies SHA-256 against
        /// <paramref name="metadata"/> before returning.
        ///
        /// The destination is written to a <c>.part</c> temp file and atomically
        /// renamed on success — partial downloads never end up at the real path.
        /// </summary>
        public Task DownloadFileAsync(
            string sessionJwt,
            FileMetadata metadata,
            string destinationPath,
            IProgress<double> progress,
            CancellationToken ct,
            byte[] distributionKey = null)
        {
            if (metadata == null) throw new ArgumentNullException(nameof(metadata));
            // A review fix: FileMetadata no longer carries a `url` field —
            // the backend's FileVersionPublic doesn't send one. Derive the path
            // from the file_version_id, which is always present.
            return DownloadEncryptedAsync(
                sessionJwt,
                path: $"/api/license/download/{Uri.EscapeDataString(metadata.FileVersionId)}",
                expectedSha256: metadata.Sha256,
                expectedSize: metadata.Size,
                destinationPath: destinationPath,
                progress: progress,
                ct: ct,
                distributionKey: distributionKey);
        }

        /// <summary>
        /// GET /api/license/gamedata/download/&lt;id&gt; — stream an encrypted
        /// gamedata bundle to <paramref name="destinationPath"/>. Same wire
        /// format as <see cref="DownloadFileAsync"/> (KAPD-magic .gisub-dist,
        /// distribution-key AES-256-CBC + HMAC) — the only difference is the
        /// URL path. Callers use this when installing a bundle alongside a
        /// translation pack.
        /// </summary>
        public Task DownloadGamedataAsync(
            string sessionJwt,
            GamedataMetadata metadata,
            string destinationPath,
            IProgress<double> progress,
            CancellationToken ct,
            byte[] distributionKey = null)
        {
            if (metadata == null) throw new ArgumentNullException(nameof(metadata));
            return DownloadEncryptedAsync(
                sessionJwt,
                path: $"/api/license/gamedata/download/{Uri.EscapeDataString(metadata.GamedataVersionId)}",
                expectedSha256: metadata.Sha256,
                expectedSize: metadata.Size,
                destinationPath: destinationPath,
                progress: progress,
                ct: ct,
                distributionKey: distributionKey);
        }

        /// <summary>
        /// Tries per download. A network failure mid-body (a stall, a dropped connection, a timeout) resumes from the
        /// bytes already on disk with HTTP Range, so a slow, flaky link finishes a ~100 MB pack instead of starting over;
        /// after the last try the part file stays and the next sync resumes it.
        /// </summary>
        internal const int DownloadAttempts = 6;

        /// <summary>The pause before try n + 2 (n from 0). Tests set it to zero.</summary>
        internal static Func<int, TimeSpan> ResumeDelay =
            n => TimeSpan.FromSeconds(n switch { 0 => 2, 1 => 5, 2 => 10, 3 => 20, _ => 30 });

        /// <summary>No byte for this long while waiting on the network ends a try (the stall watchdog).</summary>
        private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

        /// <summary>No response headers for this long ends a try.</summary>
        private static readonly TimeSpan HeadersTimeout = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Shared streaming + SHA-verify + distribution-cipher decrypt pipeline for DownloadFileAsync and
        /// DownloadGamedataAsync; only the URL path differs between them. The bytes land in a part file named after the
        /// expected SHA-256, so a resume never continues another version's file.
        /// </summary>
        private async Task DownloadEncryptedAsync(
            string sessionJwt,
            string path,
            string expectedSha256,
            long expectedSize,
            string destinationPath,
            IProgress<double> progress,
            CancellationToken ct,
            byte[] distributionKey)
        {
            if (string.IsNullOrEmpty(sessionJwt))
                throw new ArgumentException("sessionJwt required", nameof(sessionJwt));
            if (string.IsNullOrEmpty(destinationPath))
                throw new ArgumentException("destinationPath required", nameof(destinationPath));
            // A listed digest that is not 64 hex characters is refused, never treated as no digest at all.
            bool resumable = !string.IsNullOrEmpty(expectedSha256);
            if (resumable && !(expectedSha256.Length == 64 && expectedSha256.All(Uri.IsHexDigit)))
                throw new ApiException($"The server listed a malformed checksum for this download ({expectedSha256.Length} characters).");

            // One download per destination at a time: the part and staging files are shared by name.
            var gate = _destinationGates.GetOrAdd(Path.GetFullPath(destinationPath), _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await DownloadEncryptedLockedAsync(sessionJwt, path, expectedSha256, resumable, expectedSize,
                    destinationPath, progress, ct, distributionKey).ConfigureAwait(false);
            }
            finally { gate.Release(); }
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _destinationGates =
            new(StringComparer.OrdinalIgnoreCase);

        private async Task DownloadEncryptedLockedAsync(
            string sessionJwt,
            string path,
            string expectedSha256,
            bool resumable,
            long expectedSize,
            string destinationPath,
            IProgress<double> progress,
            CancellationToken ct,
            byte[] distributionKey)
        {
            string url = ResolveUrl(path);
            var parent = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                Directory.CreateDirectory(parent);

            // A well-formed digest (checked above) names the part, so a resume never continues another version's file.
            string partPath = resumable
                ? destinationPath + "." + expectedSha256[..12].ToLowerInvariant() + ".part"
                : destinationPath + ".part";
            string stagingPath = destinationPath + ".dist";
            DropOtherParts(destinationPath, partPath);
            TryDelete(stagingPath);

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await DownloadToPartAsync(sessionJwt, url, partPath, resumable ? expectedSha256 : null, expectedSize, progress, ct).ConfigureAwait(false);
                    break;
                }
                catch (ApiUnavailableException ex) when (attempt < DownloadAttempts && !ct.IsCancellationRequested)
                {
                    long kept = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
                    var pause = ResumeDelay(attempt - 1);
                    Logger.Log.Info($"Download: {ex.Message} {kept:N0} of {expectedSize:N0} bytes kept; " +
                                    $"resuming in {pause.TotalSeconds:0} s (try {attempt + 1} of {DownloadAttempts}).");
                    await Task.Delay(pause, ct).ConfigureAwait(false);
                }
            }

            // Verify SHA-256 over the whole file, read back from disk: a resumed download arrived in pieces.
            if (resumable)
            {
                string actualHex = await Sha256HexOfFileAsync(partPath, ct).ConfigureAwait(false);
                if (!string.Equals(actualHex, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(partPath);
                    throw new ApiException(
                        $"Downloaded file hash mismatch (expected {expectedSha256}, got {actualHex}).");
                }
            }

            // Out of the part's name before the in-place decrypt: a stop after it must never leave plaintext where
            // the next sync would append ciphertext.
            try { File.Move(partPath, stagingPath, overwrite: true); }
            catch (IOException ex)
            {
                TryDelete(partPath);
                throw new ApiException("Could not finalize downloaded file.", ex);
            }
            partPath = stagingPath;

            // Distribution-layer decryption. The server stores files in
            // R2 as `.gisub-dist` (KAPD-magic container, AES-256-CBC +
            // HMAC under the global distribution key). The SHA we just
            // verified is over those encrypted bytes — same thing the
            // attacker would see on the wire. Now we decrypt in place
            // so callers see the plaintext, and downstream code (the
            // machine-bound ServerKeyFileProtectionService, JSON consumers)
            // doesn't need to know about this layer.
            //
            // If the caller didn't pass a distribution key, we assume
            // the file is already plaintext (dev builds, future
            // non-protected SKUs). The magic-byte check lets us
            // distinguish the two without a separate flag.
            if (distributionKey != null &&
                GI_Subtitles.Services.Security.DistributionCipher.HasMagic(partPath))
            {
                try
                {
                    GI_Subtitles.Services.Security.DistributionCipher
                        .DecryptFileInPlace(partPath, distributionKey);
                }
                catch (CryptographicException ex)
                {
                    TryDelete(partPath);
                    throw new ApiException(
                        "Downloaded file failed distribution-layer decryption: " + ex.Message, ex);
                }
                catch (IOException)
                {
                    TryDelete(partPath);   // a full disk: the encrypted copy must not keep taking its space
                    throw;
                }
            }

            // Atomic move: only replace the real file if everything above succeeded.
            try
            {
                // One replace: a stop between a delete and a move would leave neither file.
                File.Move(partPath, destinationPath, overwrite: true);
            }
            catch (IOException ex)
            {
                TryDelete(partPath);
                throw new ApiException("Could not finalize downloaded file.", ex);
            }

            progress?.Report(1.0);
        }

        /// <summary>
        /// One try: streams the body into <paramref name="partPath"/>, continuing a part already on disk with
        /// <c>Range: bytes=N-</c>. A network failure throws ApiUnavailableException and keeps the part; a disk failure
        /// throws ApiException and drops it; the caller's cancellation keeps it for the next sync.
        /// </summary>
        private async Task DownloadToPartAsync(
            string sessionJwt, string url, string partPath, string expectedSha256, long expectedSize,
            IProgress<double> progress, CancellationToken ct)
        {
            bool resumable = expectedSha256 != null;
            long have = 0;
            if (File.Exists(partPath))
            {
                have = new FileInfo(partPath).Length;
                // Already the whole file (a stop before its check): no request when it checks out; a wrong one is
                // fetched again from byte zero in this sync.
                if (resumable && expectedSize > 0 && have == expectedSize)
                {
                    if (string.Equals(await Sha256HexOfFileAsync(partPath, ct).ConfigureAwait(false), expectedSha256,
                            StringComparison.OrdinalIgnoreCase)) return;
                    TryDelete(partPath);
                    have = 0;
                }
                // Not ours to continue, or longer than the file: start over.
                if (!resumable || (expectedSize > 0 && have > expectedSize)) { TryDelete(partPath); have = 0; }
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionJwt);
            if (have > 0) req.Headers.Range = new RangeHeaderValue(have, null);

            HttpResponseMessage response;
            // The download client has no timeout of its own (a long body is fine), so the wait for headers has one.
            using (var headersCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                headersCts.CancelAfter(HeadersTimeout);
                try
                {
                    response = await _downloadHttpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headersCts.Token)
                        .ConfigureAwait(false);
                }
                catch (HttpRequestException ex)
                {
                    throw new ApiUnavailableException("Could not reach download server.", ex);
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    throw new ApiUnavailableException("Download timed out.", ex);
                }
            }

            using (response)
            {
                bool append = false;
                if (have > 0)
                {
                    // 416, or a 206 from the wrong offset: the part does not fit the file on the server.
                    if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable ||
                        (response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.From != have))
                    {
                        TryDelete(partPath);
                        throw new ApiUnavailableException("The saved part of the download did not fit; starting over.",
                            new HttpRequestException($"HTTP {(int)response.StatusCode} for bytes={have}-"));
                    }
                    // 206: carry on from the part. A 200 is the whole file (a server without Range): start the part over.
                    append = response.StatusCode == HttpStatusCode.PartialContent;
                    if (!append) have = 0;
                }
                await ThrowIfErrorAsync(response, ct).ConfigureAwait(false);

                long total = expectedSize > 0 ? expectedSize : have + (response.Content.Headers.ContentLength ?? 0);

                // The shared download HttpClient has no timeout (a 100+ MB pack on a slow line may take any time), so a
                // connection that stays open with no bytes arriving needs this watchdog: it runs only while waiting on
                // the network, never during a disk write.
                using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                void ResetStall() { try { stallCts.CancelAfter(StallTimeout); } catch (ObjectDisposedException) { /* ct already cancelled */ } }
                void PauseStall() { try { stallCts.CancelAfter(Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { } }

                long readTotal = have;
                try
                {
                    using (var sourceStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var fileStream = new FileStream(partPath, append ? FileMode.Append : FileMode.Create,
                               FileAccess.Write, FileShare.None, 65536, useAsync: true))
                    {
                        var buffer = new byte[64 * 1024];
                        while (true)
                        {
                            int read;
                            ResetStall();
                            // A failure here is the connection (a reset, a body that ends early); translated right at
                            // the read, so a disk error while the file closes stays a disk error.
                            try { read = await sourceStream.ReadAsync(buffer, 0, buffer.Length, stallCts.Token).ConfigureAwait(false); }
                            catch (IOException ex)
                            {
                                throw new ApiUnavailableException("The download was cut off — the connection dropped. Please try again.", ex);
                            }
                            PauseStall();
                            if (read == 0) break;
                            // A slow disk is not a network stall: the write waits on the caller's token only.
                            await fileStream.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                            readTotal += read;
                            if (progress != null && total > 0)
                                progress.Report(Math.Min(1.0, (double)readTotal / total));
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // The stall watchdog fired: the caller didn't cancel. The part stays for the next try.
                    throw new ApiUnavailableException(
                        "Download stalled — no progress for " + StallTimeout.TotalSeconds + " seconds. Please try again.",
                        new TimeoutException("download stall"));
                }
                catch (IOException ex)
                {
                    // The disk, not the network: never "unavailable", which callers treat as a passing outage.
                    TryDelete(partPath);
                    throw new ApiException("Could not write downloaded file to disk.", ex);
                }

                // A body that ended cleanly but short (no Content-Length to hold it to) is a cut-off too.
                if (expectedSize > 0 && readTotal < expectedSize)
                    throw new ApiUnavailableException("The download was cut off — the connection dropped. Please try again.",
                        new IOException($"body ended at {readTotal} of {expectedSize} bytes"));
            }
        }

        private static async Task<string> Sha256HexOfFileAsync(string path, CancellationToken ct)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
            return ToHex(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false));
        }

        /// <summary>
        /// This destination's part files from another version (<c>.&lt;12 hex&gt;.part</c>) or an older build (<c>.part</c>);
        /// nothing else in the folder.
        /// </summary>
        private static void DropOtherParts(string destinationPath, string keep)
        {
            try
            {
                string full = Path.GetFullPath(destinationPath);
                string dir = Path.GetDirectoryName(full);
                string name = Path.GetFileName(full);
                foreach (string p in Directory.EnumerateFiles(dir, name + ".*"))
                {
                    string rest = Path.GetFileName(p)[name.Length..];   // ".part" or ".<12 hex>.part"
                    bool ours = rest == ".part" ||
                                (rest.Length == 18 && rest.EndsWith(".part", StringComparison.Ordinal) && rest[1..13].All(Uri.IsHexDigit));
                    if (ours && !string.Equals(Path.GetFullPath(p), Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase))
                        TryDelete(p);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Log.Warn($"Download: could not clear old part files of {destinationPath}: {ex.Message}");
            }
        }

        // ───────────────────────────────────────────────────────────────────
        //  Transport helpers
        // ───────────────────────────────────────────────────────────────────

        // quiet: a best-effort feature's failures are Info (no Sentry event, no alarm in the log), not Warn or Error.
        private Task<T> GetJsonAsync<T>(string path, string authToken, CancellationToken ct, bool quiet = false)
        {
            string url = ResolveUrl(path);
            return SendAndParseAsync<T>(() =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrEmpty(authToken))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
                return req;
            }, ct, quiet);
        }

        private Task<T> PostJsonAsync<T>(string path, object body, string authToken, CancellationToken ct)
        {
            string url = ResolveUrl(path);
            string json = Json(body);
            return SendAndParseAsync<T>(() => PostRequest(url, json, authToken), ct);
        }

        private static string Json(object body) =>
            body != null ? JsonSerializer.Serialize(body, body.GetType(), JsonDefaults.IgnoreNulls) : "{}";

        /// <summary>The request failed before there was a connection to send it on, so the server cannot have seen it.</summary>
        private static bool NeverConnected(HttpRequestException error) => error.HttpRequestError is
            HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError;

        private static HttpRequestMessage PostRequest(string url, string json, string authToken)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url);
            if (!string.IsNullOrEmpty(authToken))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
            // StringContent must be freshly allocated per attempt — it holds
            // a stream whose position is advanced by the first SendAsync.
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            return req;
        }

        /// <summary>
        /// Send a request with exponential-backoff retry for transient server
        /// failures. The caller passes a <paramref name="requestFactory"/>
        /// rather than a single <see cref="HttpRequestMessage"/> because a
        /// given request instance can only be sent once (its Content stream
        /// is consumed) — each retry builds a fresh one.
        ///
        /// What we retry:
        ///   - HTTP 5xx (server error)
        ///   - HttpRequestException (DNS / TLS / connection-refused)
        ///   - TaskCanceledException from the client-side 30 s timeout
        /// What we do NOT retry:
        ///   - Any 4xx (401/403/404/409/422 — retrying won't help, and 401
        ///     triggers the re-login flow which we don't want to thrash)
        ///   - User cancellation (ct.IsCancellationRequested)
        ///
        /// Budget: 4 total attempts with 500 ms / 1 s / 2 s sleeps between —
        /// roughly 3.5 s of back-off in the worst case, which is noticeable
        /// but still better than 4× separate manual retries from the callers.
        /// </summary>
        private async Task<T> SendAndParseAsync<T>(
            Func<HttpRequestMessage> requestFactory,
            CancellationToken ct,
            bool quiet = false,
            Action<HttpRequestException> onNetworkError = null)
        {
            void Note(string message)
            {
                if (quiet) Logger.Log.Info(message);
                else Logger.Log.Warn(message);
            }

            const int MaxAttempts = 4;
            // Delays between attempts 1→2, 2→3, 3→4 (no delay after final).
            var backoff = new[] { 500, 1000, 2000 };

            Exception lastTransient = null;
            Uri lastUri = null;

            for (int attempt = 0; attempt < MaxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();

                using (var req = requestFactory())
                {
                    lastUri = req.RequestUri;
                    HttpResponseMessage response;
                    try
                    {
                        response = await _sharedHttpClient
                            .SendAsync(req, HttpCompletionOption.ResponseContentRead, ct)
                            .ConfigureAwait(false);
                    }
                    catch (HttpRequestException ex)
                    {
                        onNetworkError?.Invoke(ex);
                        lastTransient = ex;
                        if (attempt + 1 < MaxAttempts)
                        {
                            Note(
                                $"API {lastUri} attempt {attempt + 1}/{MaxAttempts} network error: {ex.Message} — retrying in {backoff[attempt]} ms");
                            try { await Task.Delay(backoff[attempt], ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) { throw; }
                            continue;
                        }
                        throw new ApiUnavailableException(
                            "We couldn't reach Kaption's servers. Check your internet and try again.", ex);
                    }
                    catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
                    {
                        // Client-side 30 s timeout (not user cancellation).
                        lastTransient = ex;
                        if (attempt + 1 < MaxAttempts)
                        {
                            Note(
                                $"API {lastUri} attempt {attempt + 1}/{MaxAttempts} timed out — retrying in {backoff[attempt]} ms");
                            try { await Task.Delay(backoff[attempt], ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) { throw; }
                            continue;
                        }
                        throw new ApiUnavailableException(
                            "The request to Kaption's servers took too long. Try again in a moment.", ex);
                    }

                    using (response)
                    {
                        int status = (int)response.StatusCode;

                        // Retry on 5xx (transient server failure). Everything
                        // else — including 4xx — gets classified by
                        // ThrowIfErrorAsync below so callers see the correct
                        // exception type (ForbiddenException, not a generic
                        // "server error").
                        if (status >= 500 && attempt + 1 < MaxAttempts)
                        {
                            // Drain the body so the connection can be reused.
                            string _ = response.Content != null
                                ? await response.Content.ReadAsStringAsync().ConfigureAwait(false)
                                : null;
                            Note(
                                $"API {lastUri} attempt {attempt + 1}/{MaxAttempts} HTTP {status} — retrying in {backoff[attempt]} ms");
                            lastTransient = new HttpRequestException($"HTTP {status}");
                            try { await Task.Delay(backoff[attempt], ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) { throw; }
                            continue;
                        }

                        // Classify non-success responses (including 5xx after
                        // the retry budget is exhausted) into typed exceptions.
                        await ThrowIfErrorAsync(response, ct, quiet).ConfigureAwait(false);

                        string responseText = response.Content != null
                            ? await response.Content.ReadAsStringAsync().ConfigureAwait(false)
                            : string.Empty;

                        if (string.IsNullOrWhiteSpace(responseText))
                            return default;

                        try
                        {
                            return JsonSerializer.Deserialize<T>(responseText, JsonDefaults.Options);
                        }
                        catch (JsonException ex)
                        {
                            string parseFailure = $"Failed to parse API response from {req.RequestUri}: {ex.Message}";
                            if (quiet) Logger.Log.Info(parseFailure);
                            else Logger.Log.Error(parseFailure);
                            throw new ApiException("Kaption's servers returned an unexpected response.", ex);
                        }
                    }
                }
            }

            // Should be unreachable — every branch above either continues or
            // throws. Keep a defensive throw so a future edit doesn't silently
            // return default(T) on exhaustion.
            throw new ApiUnavailableException(
                "Kaption's servers did not respond after several retries.",
                lastTransient ?? new Exception($"retry budget exhausted for {lastUri}"));
        }

        private static async Task ThrowIfErrorAsync(HttpResponseMessage response, CancellationToken ct, bool quiet = false)
        {
            if (response.IsSuccessStatusCode)
                return;

            string body = null;
            try
            {
                if (response.Content != null)
                    body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Non-fatal: we still classify by status code below.
                if (quiet) Logger.Log.Info($"Could not read error response body: {ex.Message}");
                else Logger.Log.Warn($"Could not read error response body: {ex.Message}");
            }

            ApiError parsed = null;
            if (!string.IsNullOrWhiteSpace(body))
            {
                try { parsed = JsonSerializer.Deserialize<ApiError>(body, JsonDefaults.Options); }
                catch (JsonException) { /* not JSON — leave parsed=null and use status code only */ }
            }

            int status = (int)response.StatusCode;
            string returned = $"API call returned HTTP {status} from {response.RequestMessage?.RequestUri}: {parsed?.Describe() ?? body ?? "(no body)"}";
            if (quiet) Logger.Log.Info(returned);
            else Logger.Log.Warn(returned);

            // Split 401 from 403 — prior to this, tier-denied responses
            // (e.g. free_beta user hitting a Pro-only file) triggered the
            // re-login dialog, which was confusing and scared users into
            // thinking the app was broken. Both still log the server's
            // "describe" text, but only 401 clears the session.
            if (status == 401)
            {
                throw new UnauthorizedException(parsed?.Describe()
                    ?? "Your Kaption session has expired. Please sign in again.");
            }
            if (status == 403)
            {
                throw new ForbiddenException(parsed?.Describe()
                    ?? "Your account doesn't have access to this feature.");
            }

            if (status >= 500)
            {
                throw new ApiUnavailableException(
                    "Kaption's servers reported an internal error. Please try again in a moment.",
                    new HttpRequestException($"HTTP {status}: {parsed?.Describe() ?? body}"));
            }

            throw new ApiValidationException(response.StatusCode, parsed ?? new ApiError());
        }

        private string ResolveUrl(string pathOrUrl)
        {
            if (string.IsNullOrEmpty(pathOrUrl))
                throw new ArgumentException("path or url required", nameof(pathOrUrl));
            if (pathOrUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                pathOrUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return pathOrUrl;
            if (!pathOrUrl.StartsWith("/", StringComparison.Ordinal))
                pathOrUrl = "/" + pathOrUrl;
            return _baseUrl + pathOrUrl;
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (IOException ex)
            {
                Logger.Log.Warn($"Could not delete temp file {path}: {ex.Message}");
            }
        }

        private static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
                sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
        }
    }
}
