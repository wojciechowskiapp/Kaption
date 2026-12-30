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
    public class ApiException : Exception
    {
        public ApiException(string message) : base(message) { }
        public ApiException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>HTTP 401 means the device session is no longer valid.</summary>
    public sealed class UnauthorizedException : ApiException
    {
        public UnauthorizedException(string message) : base(message) { }
    }

    /// <summary>
    /// A 403 denies the action on a valid session. Signing in again cannot fix it.
    /// </summary>
    public sealed class ForbiddenException : ApiException
    {
        public ForbiddenException(string message) : base(message) { }
    }

    public sealed class ApiUnavailableException : ApiException
    {
        public ApiUnavailableException(string message, Exception inner) : base(message, inner) { }
    }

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
    /// HTTP 410 retires this scheme. Clear the cache and obtain a new secret and scheme.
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

    /// <summary>
    /// A 67 MB dictionary on a slow link can exceed the API's 30-second limit.
    /// Stream with a separate client.
    /// </summary>
    public sealed partial class KaptionApiClient
    {
        // Bound server-supplied iterations to prevent weak derivation
        // on stolen files or excessive startup work.
        public const int MinPbkdf2Iterations = 50_000;
        public const int MaxPbkdf2Iterations = 500_000;
        public const int FileProtectionSchemeVersion = 1;

        private static readonly HttpClient _sharedHttpClient = CreateHttpClient(TimeSpan.FromSeconds(30));
        private static readonly HttpClient _downloadHttpClient = CreateHttpClient(Timeout.InfiniteTimeSpan);

        private readonly string _baseUrl;

        public KaptionApiClient()
        {
            _baseUrl = (Config.Get("ApiUrl", "https://api.kaption.one") ?? "https://api.kaption.one")
                .TrimEnd('/');
        }

        public KaptionApiClient(string baseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new ArgumentException("baseUrl must be non-empty", nameof(baseUrl));
            _baseUrl = baseUrl.TrimEnd('/');
        }

        private static HttpClient CreateHttpClient(TimeSpan timeout)
        {
            // Refresh DNS every five minutes as Cloudflare rotates addresses. Allow extra HTTP/2 connections
            // when an R2 sync fills one connection's streams.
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

        /// <summary>Exchange the short-lived loopback token for a device session.</summary>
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
        /// may have stored, and the counts would be counted twice. <paramref name="days"/> are asked for at every attempt, so none
        /// carries them once the player said no. They are totals: the server keeps the larger ones.
        /// </summary>
        public async Task<HeartbeatResponse> HeartbeatAsync(
            string sessionJwt, CancellationToken ct, int? activeSeconds = null, UsagePayload usage = null, Action<bool> usageMayHaveLeft = null,
            Func<IReadOnlyList<PlayDay>> days = null)
        {
            if (string.IsNullOrEmpty(sessionJwt))
                throw new ArgumentException("sessionJwt required", nameof(sessionJwt));

            // An excessive value can indicate the accumulator missed a reset.
            int? body = null;
            if (activeSeconds.HasValue && activeSeconds.Value > 0)
            {
                int s = activeSeconds.Value;
                if (s > 3600) s = 3600;
                body = s;
            }

            string Body(UsagePayload counts)
            {
                var play = days?.Invoke();
                return Json(body.HasValue || counts != null || play != null ? new HeartbeatRequest(body, counts, play) : null);
            }
            string url = ResolveUrl("/api/license/heartbeat");
            int attempts = 0;
            var answer = await SendAndParseAsync<HeartbeatResponse>(
                () =>
                {
                    if (attempts++ > 0) return PostRequest(url, Body(null), sessionJwt);
                    usageMayHaveLeft?.Invoke(true);
                    return PostRequest(url, Body(usage), sessionJwt);
                }, ct,
                onNetworkError: error => { if (attempts == 1 && NeverConnected(error)) usageMayHaveLeft?.Invoke(false); }).ConfigureAwait(false);
            if (answer != null) answer.AnsweredFirstAttempt = attempts == 1;
            return answer;
        }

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
        /// The session identifies the activation. Repeated requests within the TTL return the same 32-byte secret.
        /// Never log device_secret_b64. The server permits six calls per device per ten minutes.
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
                    // The transport consumes Retry-After, so use a 60-second fallback.
                    throw new RateLimitedException(TimeSpan.FromSeconds(60));
                }
                throw;
            }

            ValidateFileProtectionKeyResponse(body);
            return body;
        }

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
        /// The endpoint sends unpadded base64url (RFC 4648 §5). Convert expects standard base64.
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
        /// Tier filtering uses cookies.
        /// The unauthenticated desktop receives free_beta announcements.
        /// </summary>
        public async Task<IReadOnlyList<AnnouncementPublic>> GetAnnouncementsAsync(CancellationToken ct)
        {
            var envelope = await GetJsonAsync<ApiListEnvelope<AnnouncementPublic>>(
                "/api/announcements/active", authToken: null, ct).ConfigureAwait(false);
            return envelope?.Items ?? Array.Empty<AnnouncementPublic>();
        }

        /// <summary>
        /// A ranking 401 must leave the session intact. Debug fixtures receive no credentials.
        /// Use ISO time or 0 for since to request standings after newer scores.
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
        /// GET /api/app/build-guides/{game}/{slug} — a character's long build guide as JSON text, null when it has none. Best effort:
        /// every failure is logged at Info and thrown to the caller (BuildGuides), and a 401 never reaches the licence. One attempt: the
        /// server counts each, and the caller asks again later by itself.
        /// </summary>
        internal async Task<string> GetBuildGuideAsync(string sessionJwt, string game, string slug, CancellationToken ct)
        {
            try
            {
                return (await GetJsonAsync<JsonElement>($"/api/app/build-guides/{game}/{slug}", sessionJwt, ct, quiet: true, attempts: 1).ConfigureAwait(false)).GetRawText();
            }
            catch (ApiValidationException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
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
            CancellationToken ct,
            string game = null,
            string report = null)
        {
            if (string.IsNullOrEmpty(sessionJwt))
                throw new ArgumentException("sessionJwt required", nameof(sessionJwt));
            if (string.IsNullOrWhiteSpace(message))
                throw new ArgumentException("message required", nameof(message));

            var body = new FeedbackRequest(message.Trim(), clientVersion, game, report);
            var resp = await PostJsonAsync<FeedbackResponse>(
                "/api/feedback", body, sessionJwt, ct).ConfigureAwait(false);
            return resp ?? new FeedbackResponse { Ok = false };
        }

        /// <summary>
        /// A 10 MB attachment can take minutes. Retrying could store it twice.
        /// </summary>
        public async Task AddFeedbackFileAsync(string sessionJwt, string noteId, string name, byte[] file, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Put, ResolveUrl($"/api/feedback/{Uri.EscapeDataString(noteId)}/files"))
            {
                Content = FeedbackFileForm(name, file),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionJwt);
            using var response = await _downloadHttpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            await ThrowIfErrorAsync(response, ct, quiet: true).ConfigureAwait(false);
        }

        // Keep personal filenames out of URL logs.
        // Quote form names explicitly for the Worker's parser.
        internal static MultipartFormDataContent FeedbackFileForm(string name, byte[] file)
        {
            var bytes = new ByteArrayContent(file);
            bytes.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"file\"", FileName = "\"file\"" };
            return new MultipartFormDataContent { { new StringContent(name), "\"name\"" }, bytes };
        }

        /// <summary>
        /// Later reports replace this run's row.
        /// Reporting failures, including 401, must leave the session intact.
        /// </summary>
        public Task SendDeviceReportAsync(string sessionJwt, long session, string game, string version, string report, CancellationToken ct)
        {
            string url = ResolveUrl("/api/app/device-report");
            string json = Json(new DeviceReportRequest
            {
                Session = session, Game = game?.Trim().ToLowerInvariant(), Version = version,
                Report = System.Text.Json.Nodes.JsonNode.Parse(report),
            });
            return SendAndParseAsync<JsonElement>(() => PostRequest(url, json, sessionJwt), ct, quiet: true);
        }

        /// <summary>
        /// Repeated requests return the existing code, so opening the dialog again is safe.
        /// </summary>
        public Task<ReferralMeResponse> EnsureReferralCodeAsync(string sessionJwt, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(sessionJwt))
                throw new ArgumentException("sessionJwt required", nameof(sessionJwt));
            return PostJsonAsync<ReferralMeResponse>("/api/referrals/ensure-code", body: null, authToken: sessionJwt, ct);
        }

        /// <summary>
        /// The server accepts one referral within seven days of signup.
        /// Preserve typed errors for the UI.
        /// </summary>
        public async Task AttributeReferralAsync(string sessionJwt, string code, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(sessionJwt))
                throw new ArgumentException("sessionJwt required", nameof(sessionJwt));
            if (string.IsNullOrWhiteSpace(code))
                throw new ArgumentException("code required", nameof(code));

            var body = new AttributeReferralRequest(code.Trim().ToUpperInvariant());
            // Success returns only an ok flag.
            await PostJsonAsync<object>("/api/referrals/attribute", body, sessionJwt, ct)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Validate contact details for the chosen delivery method
        /// before submitting for manual review.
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
        /// Request the installed pack's paired bundle so a release between syncs cannot mix versions.
        /// Older servers ignore this parameter.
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

        internal static string BuildGamedataListUrl(string game, string pairFileVersionId)
        {
            string url = $"/api/license/gamedata?game={Uri.EscapeDataString(game ?? string.Empty)}";
            if (!string.IsNullOrWhiteSpace(pairFileVersionId))
                url += $"&pair={Uri.EscapeDataString(pairFileVersionId)}";
            return url;
        }

        /// <summary>
        /// Report progress from 0 to 1.
        /// Publish the temporary file only after SHA-256 verification.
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
            // The catalogue supplies a file version ID without a download URL.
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
        /// Bundles and packs share the KAPD distribution format (AES-256-CBC and HMAC).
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

        // Keep partial downloads across retries and syncs so a dropped
        // connection does not restart a 100 MB transfer.
        internal const int DownloadAttempts = 6;

        internal static Func<int, TimeSpan> ResumeDelay =
            n => TimeSpan.FromSeconds(n switch { 0 => 2, 1 => 5, 2 => 10, 3 => 20, _ => 30 });

        private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

        // An API error is a short JSON object. A page of a proxy or a hotel network can be any size.
        private const long MaxErrorBytes = 64 * 1024;
        private const int MaxLoggedError = 500;

        private static readonly TimeSpan HeadersTimeout = TimeSpan.FromSeconds(60);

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
            // Never interpret a malformed digest as permission to skip verification.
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

            // Key partial downloads by digest to prevent resuming another version.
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

            // Verify the complete file on disk, including bytes from earlier attempts.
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

            // Rename before decrypting so an interrupted sync
            // cannot append ciphertext to plaintext.
            try { File.Move(partPath, stagingPath, overwrite: true); }
            catch (IOException ex)
            {
                TryDelete(partPath);
                throw new ApiException("Could not finalize downloaded file.", ex);
            }
            partPath = stagingPath;

            // The digest covers encrypted R2 bytes. KAPD magic distinguishes protected downloads from plaintext.
            // Downstream consumers expect the distribution layer removed before machine-bound protection.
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
                    TryDelete(partPath);   // free the encrypted copy when disk space runs out
                    throw;
                }
            }

            try
            {
                // Deleting first risks losing both copies on interruption.
                File.Move(partPath, destinationPath, overwrite: true);
            }
            catch (IOException ex)
            {
                TryDelete(partPath);
                throw new ApiException("Could not finalize downloaded file.", ex);
            }

            progress?.Report(1.0);
        }

        // Keep partial files after network errors or cancellation.
        // Discard them on disk failures.
        private async Task DownloadToPartAsync(
            string sessionJwt, string url, string partPath, string expectedSha256, long expectedSize,
            IProgress<double> progress, CancellationToken ct)
        {
            bool resumable = expectedSha256 != null;
            long have = 0;
            if (File.Exists(partPath))
            {
                have = new FileInfo(partPath).Length;
                // A previous run may have finished downloading before it could verify the file.
                if (resumable && expectedSize > 0 && have == expectedSize)
                {
                    if (string.Equals(await Sha256HexOfFileAsync(partPath, ct).ConfigureAwait(false), expectedSha256,
                            StringComparison.OrdinalIgnoreCase)) return;
                    TryDelete(partPath);
                    have = 0;
                }
                if (!resumable || (expectedSize > 0 && have > expectedSize)) { TryDelete(partPath); have = 0; }
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionJwt);
            if (have > 0) req.Headers.Range = new RangeHeaderValue(have, null);

            HttpResponseMessage response;
            // Limit the wait for headers independently of the unbounded body transfer.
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
                    // A 416 or mismatched 206 offset invalidates the partial file.
                    if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable ||
                        (response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.From != have))
                    {
                        TryDelete(partPath);
                        throw new ApiUnavailableException("The saved part of the download did not fit; starting over.",
                            new HttpRequestException($"HTTP {(int)response.StatusCode} for bytes={have}-"));
                    }
                    // A server ignoring Range returns a full 200 body.
                    // Appending it would duplicate bytes.
                    append = response.StatusCode == HttpStatusCode.PartialContent;
                    if (!append) have = 0;
                }
                await ThrowIfErrorAsync(response, ct).ConfigureAwait(false);

                long total = expectedSize > 0 ? expectedSize : have + (response.Content.Headers.ContentLength ?? 0);

                // Limit network inactivity only.
                // Slow disk writes must not trigger the stall watchdog.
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
                            // Classify failures at the read so a disk
                            // error on close stays a disk error.
                            try { read = await sourceStream.ReadAsync(buffer, 0, buffer.Length, stallCts.Token).ConfigureAwait(false); }
                            catch (IOException ex)
                            {
                                throw new ApiUnavailableException("The download was cut off — the connection dropped. Please try again.", ex);
                            }
                            PauseStall();
                            if (read == 0) break;
                            await fileStream.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                            readTotal += read;
                            if (progress != null && total > 0)
                                progress.Report(Math.Min(1.0, (double)readTotal / total));
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // A stall allows resuming the partial download on retry.
                    throw new ApiUnavailableException(
                        "Download stalled — no progress for " + StallTimeout.TotalSeconds + " seconds. Please try again.",
                        new TimeoutException("download stall"));
                }
                catch (IOException ex)
                {
                    // Callers retry network outages. Disk failures need separate handling.
                    TryDelete(partPath);
                    throw new ApiException("Could not write downloaded file to disk.", ex);
                }

                // A clean EOF without Content-Length can still hide a truncated transfer.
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

        // Optional features log failures at Info to avoid unnecessary Sentry events.

        private const int UsualAttempts = 4;

        private Task<T> GetJsonAsync<T>(string path, string authToken, CancellationToken ct, bool quiet = false, int attempts = UsualAttempts)
        {
            string url = ResolveUrl(path);
            return SendAndParseAsync<T>(() =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrEmpty(authToken))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
                return req;
            }, ct, quiet, attempts: attempts);
        }

        private Task<T> PostJsonAsync<T>(string path, object body, string authToken, CancellationToken ct)
        {
            string url = ResolveUrl(path);
            string json = Json(body);
            return SendAndParseAsync<T>(() => PostRequest(url, json, authToken), ct);
        }

        private static string Json(object body) =>
            body != null ? JsonSerializer.Serialize(body, body.GetType(), JsonDefaults.IgnoreNulls) : "{}";

        // Before connection the server cannot have received the request.
        private static bool NeverConnected(HttpRequestException error) => error.HttpRequestError is
            HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError;

        private static HttpRequestMessage PostRequest(string url, string json, string authToken)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url);
            if (!string.IsNullOrEmpty(authToken))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
            // Each send consumes the content stream. Rebuild it on every attempt.
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            return req;
        }

        // Retry transient server errors, connection failures and client timeouts.
        // Never retry caller cancellation or 4xx.
        private async Task<T> SendAndParseAsync<T>(
            Func<HttpRequestMessage> requestFactory,
            CancellationToken ct,
            bool quiet = false,
            Action<HttpRequestException> onNetworkError = null,
            int attempts = UsualAttempts)
        {
            void Note(string message)
            {
                if (quiet) Logger.Log.Info(message);
                else Logger.Log.Warn(message);
            }

            var backoff = new[] { 500, 1000, 2000 };

            Exception lastTransient = null;
            Uri lastUri = null;

            for (int attempt = 0; attempt < attempts; attempt++)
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
                        if (attempt + 1 < attempts)
                        {
                            Note(
                                $"API {lastUri} attempt {attempt + 1}/{attempts} network error: {ex.Message} — retrying in {backoff[attempt]} ms");
                            try { await Task.Delay(backoff[attempt], ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) { throw; }
                            continue;
                        }
                        throw new ApiUnavailableException(
                            "We couldn't reach Kaption's servers. Check your internet and try again.", ex);
                    }
                    catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
                    {
                        lastTransient = ex;
                        if (attempt + 1 < attempts)
                        {
                            Note(
                                $"API {lastUri} attempt {attempt + 1}/{attempts} timed out — retrying in {backoff[attempt]} ms");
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

                        // Preserve specific client errors so callers can
                        // distinguish access denial from an outage.
                        if (status >= 500 && attempt + 1 < attempts)
                        {
                            // Drain the body so the connection can be reused.
                            string _ = response.Content != null
                                ? await response.Content.ReadAsStringAsync().ConfigureAwait(false)
                                : null;
                            Note(
                                $"API {lastUri} attempt {attempt + 1}/{attempts} HTTP {status} — retrying in {backoff[attempt]} ms");
                            lastTransient = new HttpRequestException($"HTTP {status}");
                            try { await Task.Delay(backoff[attempt], ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) { throw; }
                            continue;
                        }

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

            throw new ApiUnavailableException(
                "Kaption's servers did not respond after several retries.",
                lastTransient ?? new Exception($"retry budget exhausted for {lastUri}"));
        }

        private static async Task ThrowIfErrorAsync(HttpResponseMessage response, CancellationToken ct, bool quiet = false)
        {
            if (response.IsSuccessStatusCode)
                return;

            string body = null;
            // A refused session has to be reported even when the caller gave up while its explanation was still coming.
            bool refused = response.StatusCode == HttpStatusCode.Unauthorized;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(StallTimeout);
                await response.Content.LoadIntoBufferAsync(MaxErrorBytes, timeout.Token).ConfigureAwait(false);
                body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && !refused)
            {
                throw;
            }
            catch (Exception ex)
            {
                // HTTP status still identifies the failure without a readable body.
                if (quiet) Logger.Log.Info($"Could not read error response body: {ex.Message}");
                else Logger.Log.Warn($"Could not read error response body: {ex.Message}");
            }

            if (!refused) ct.ThrowIfCancellationRequested();
            ApiError parsed = null;
            if (!string.IsNullOrWhiteSpace(body))
            {
                try { parsed = JsonSerializer.Deserialize<ApiError>(body, JsonDefaults.Options); }
                catch (JsonException) { }
            }

            int status = (int)response.StatusCode;
            string said = parsed?.Describe() ?? body ?? "(no body)";
            if (said.Length > MaxLoggedError) said = said[..MaxLoggedError] + "…";
            string returned = $"API call returned HTTP {status} from {response.RequestMessage?.RequestUri}: {said}";
            if (quiet) Logger.Log.Info(returned);
            else Logger.Log.Warn(returned);

            // Only 401 clears the session.
            // A denied feature must never prompt the player to sign in again.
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
                    new HttpRequestException($"HTTP {status}: {said}"));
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
