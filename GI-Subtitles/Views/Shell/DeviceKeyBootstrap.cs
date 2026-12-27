using System;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Security;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views.Shell
{
    /// <summary>
    /// Fetches and stores this PC's file-protection secret (POST /api/app/file-protection-key). Used silently by the
    /// setup window's "Przygotowuję" step and, with its own window, by returning users whose key is missing.
    /// Three attempts (now, +1 s, +3 s), 10 s each; stops early on answers a retry cannot fix.
    /// </summary>
    public static class DeviceKeyBootstrap
    {
        /// <summary>What the fetch ended with: <see cref="Error"/> is null when the key is stored.</summary>
        /// <param name="Error">A message for the user, or null on success.</param>
        /// <param name="SessionRefused">The server refused the stored sign-in (401): only a new sign-in helps.</param>
        public sealed record Result(string Error, bool SessionRefused = false);

        private static readonly SemaphoreSlim OneAtATime = new(1, 1);

        /// <summary>
        /// Without a window: fetches the key when there is none, and gives one past its date a new date. Returns whether
        /// files can be opened. A failure changes nothing: the next heartbeat or subtitle check asks again.
        /// </summary>
        public static async Task<bool> EnsureAsync(LicenseService license, TimeSpan limit, KaptionApiClient api = null)
        {
            if (license == null) return false;
            using var cts = new CancellationTokenSource(limit);
            try
            {
                await OneAtATime.WaitAsync(cts.Token).ConfigureAwait(false);
                try
                {
                    if (license.CurrentActivation is { FileKeyNeedsRenewal: true } current && !license.IsSignedOut)
                        await FetchAsync(license, current.DeviceSessionJwt, (_, fallback) => fallback, cts.Token, api).ConfigureAwait(false);
                }
                finally { OneAtATime.Release(); }
            }
            catch (OperationCanceledException)
            {
                Logger.Log.Info("DeviceKeyBootstrap: no answer in time; the key is asked for again later.");
            }
            return license.CurrentActivation?.HasDeviceFileProtectionSecret == true;
        }

        public static async Task<Result> FetchAsync(LicenseService license, string deviceSessionJwt,
                                                   Func<string, string, string> L, CancellationToken ct = default,
                                                   KaptionApiClient api = null)
        {
            if (license == null) throw new ArgumentNullException(nameof(license));
            // Always the server's word, never the token's exp on this PC's clock: the Worker accepts a signed token for a
            // live, unrevoked device whatever its exp (since 2026-12-02). Only its 401 sends the player to the sign-in.
            int[] backoffMs = { 1000, 3000 };
            int maxAttempts = backoffMs.Length + 1;
            string lastError = null;

            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(10_000);
                    var resp = await (api ?? new KaptionApiClient()).FetchFileProtectionKeyAsync(deviceSessionJwt, cts.Token).ConfigureAwait(true);
                    if (resp == null || string.IsNullOrEmpty(resp.DeviceSecretB64))
                    {
                        lastError = L("shell_Protect_Err_Generic", "Check your internet connection and try again.");
                    }
                    else if (!Persist(license, resp))
                    {
                        Logger.Log.Error("DeviceKeyBootstrap: Persist returned false; the activation went missing during bootstrap.");
                        return new Result(L("shell_Protect_Err_Store", "Couldn't save the key on this PC. Restart Kaption and sign in again."));
                    }
                    else
                    {
                        return new Result(null);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (UnauthorizedException ex)
                {
                    Logger.Log.Warn($"DeviceKeyBootstrap: unauthorised: {ex.Message}");
                    return Refused(license, deviceSessionJwt, L);
                }
                catch (FileProtectionKeyUnavailableException ex)
                {
                    Logger.Log.Warn($"DeviceKeyBootstrap: device not registered: {ex.Message}");
                    return new Result(L("shell_Protect_Err_Device", "This PC isn't registered. Restart Kaption to sign in again."));
                }
                catch (RateLimitedException ex)
                {
                    Logger.Log.Warn($"DeviceKeyBootstrap: rate limited (retry-after {ex.RetryAfter.TotalSeconds:N0}s)");
                    return new Result(string.Format(L("shell_Protect_Err_Busy_Format", "The server is busy. Try again in {0} s."),
                        Math.Max(1, (int)ex.RetryAfter.TotalSeconds)));
                }
                catch (Exception ex)
                {
                    lastError = LicenseService.IsWrongClock(ex)
                        ? L("Login_Error_Clock", "The date or time on this PC looks wrong, so Kaption can't connect safely. Set them right and try again.")
                        : L("shell_Protect_Err_Generic", "Check your internet connection and try again.");
                    Logger.Log.Warn($"DeviceKeyBootstrap: attempt {attempt + 1}/{maxAttempts} failed ({ex.GetType().Name}: {ex.Message})");
                }
                if (attempt + 1 < maxAttempts) await Task.Delay(backoffMs[attempt], ct).ConfigureAwait(true);
            }
            return new Result(lastError);
        }

        /// <summary>
        /// Kept, the refused token came back on every start and "restart to sign in" was all the player ever saw
        /// (2026-12-02); forgotten, the sign-in follows now or at the next start.
        /// </summary>
        private static Result Refused(LicenseService license, string deviceSessionJwt, Func<string, string, string> L)
        {
            license.ReportRemoteRevocation("file key 401", deviceSessionJwt);
            return new Result(L("shell_Protect_Err_Expired", "Your sign-in expired. Restart Kaption to sign in again."), SessionRefused: true);
        }

        private static bool Persist(LicenseService license, FileProtectionKeyResponse resp)
        {
            byte[] secret = KaptionApiClient.DecodeBase64Url(resp.DeviceSecretB64);
            bool ok = license.SetFileProtectionSecret(secret, ParseIso(resp.IssuedAt), ParseIso(resp.ExpiresAt), resp.Version, resp.PbkdfIterations);
            Logger.Log.Info($"DeviceKeyBootstrap: secret stored (len={secret.Length}, version={resp.Version}, iters={resp.PbkdfIterations}, persisted={ok}).");
            return ok;
        }

        internal static long? ParseIso(string iso)
        {
            if (string.IsNullOrEmpty(iso)) return null;
            if (!DateTime.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out DateTime utc))
                return null;
            return new DateTimeOffset(utc.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(utc, DateTimeKind.Utc) : utc.ToUniversalTime())
                .ToUnixTimeMilliseconds();
        }
    }
}
