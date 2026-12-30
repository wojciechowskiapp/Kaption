using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Usage;

namespace GI_Subtitles.Services.Security
{
    /// <summary>Each recoverable sign-in failure needs its own UI state.</summary>
    public enum ActivationFailureReason
    {
        None = 0,
        UserCancelled,
        Timeout,
        NetworkError,
        /// <summary>Certificate dates can signal an incorrect PC clock.</summary>
        WrongClock,
        ServerRejected,
        MaxDevicesReached,
        ProviderError,
        Unknown,
    }

    public sealed class ActivationResult
    {
        public bool Success { get; }
        public ActivationData Data { get; }
        public ActivationFailureReason FailureReason { get; }
        public string FailureMessage { get; }

        private ActivationResult(bool success, ActivationData data, ActivationFailureReason reason, string message)
        {
            Success = success;
            Data = data;
            FailureReason = reason;
            FailureMessage = message;
        }

        public static ActivationResult Ok(ActivationData data) =>
            new ActivationResult(true, data, ActivationFailureReason.None, null);

        public static ActivationResult Fail(ActivationFailureReason reason, string message) =>
            new ActivationResult(false, null, reason, message);
    }

    /// <summary>
    /// Guard activation reads and writes with _stateLock. Deliver changes on the WPF dispatcher when available.
    /// Licensing failures must leave the app running.
    /// </summary>
    public sealed class LicenseService : IDisposable
    {
        // Hourly checks bound the delay in detecting revocation.
        // OCR startup also checks stale sessions.
        private static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromHours(1);

        // Match the server's OAuth state lifetime.
        private static readonly TimeSpan ActivationTimeout = TimeSpan.FromMinutes(10);

        private readonly object _stateLock = new object();
        private readonly KaptionApiClient _api;

        private ActivationData _current;
        private Timer _heartbeatTimer;
        private bool _disposed;

        // Start each process with no evidence of a recent successful heartbeat.
        private DateTime _lastHeartbeatAtUtc = DateTime.MinValue;

        // Serialize simultaneous OCR starts to avoid duplicate heartbeats.
        private readonly SemaphoreSlim _ensureFreshGate = new SemaphoreSlim(1, 1);

        // Read active OCR seconds immediately before sending.
        // The provider must avoid UI work and I/O.
        private Func<int> _activeSecondsProvider;

        // Acknowledge only the seconds actually sent on success. Keep failed attempts pending.
        private Action<int> _onHeartbeatAcknowledged;

        // After retries at 5, 15 and 30 minutes, resume the hourly
        // interval to limit traffic during long outages.
        private int _consecutiveHeartbeatFailures;

        /// <summary>
        /// Certificate dates or an already expired renewal can indicate clock skew.
        /// Direct the player to the clock.
        /// </summary>
        public bool ClockLooksWrong { get; private set; }

        public event EventHandler ActivationStateChanged;

        public LicenseService() : this(new KaptionApiClient()) { }

        public LicenseService(KaptionApiClient api)
        {
            _api = api ?? throw new ArgumentNullException(nameof(api));

            var loaded = ActivationStore.Load();
            lock (_stateLock) { _current = loaded; }
            LastUserId = loaded?.UserId;
            if (loaded != null)
                Logger.Log.Info(
                    $"License: loaded cached activation (expires {loaded.ExpiresAtUtc:u}, " +
                    $"hasFileProtSecret={loaded.HasDeviceFileProtectionSecret}, " +
                    $"secretLen={loaded.DeviceFileProtectionSecret?.Length ?? 0}, " +
                    $"scheme={loaded.DeviceFileProtectionSchemeVersion}).");
        }

        /// <summary>The account of the newest session this run has seen, also after it ended. Never a sign that anybody is signed in.</summary>
        public string LastUserId { get; private set; }

        public bool IsActivated
        {
            get
            {
                lock (_stateLock)
                {
                    if (_current == null) return false;
                    var now = DateTime.UtcNow;
                    if (now >= _current.ExpiresAtUtc) return false;
                    // Only a server 401 rejects the token. A clock rollback beyond NTP tolerance requires a fresh heartbeat
                    // so winding the clock back cannot extend offline use.
                    var rollbackAllowance = TimeSpan.FromMinutes(10);
                    if (now + rollbackAllowance < _current.StoredAtUtc) return false;
                    return true;
                }
            }
        }

        public bool IsSignedOut
        {
            get { lock (_stateLock) return string.IsNullOrEmpty(_current?.DeviceSessionJwt); }
        }

        /// <summary>This is the live activation. Callers must not mutate it.</summary>
        public ActivationData CurrentActivation
        {
            get { lock (_stateLock) return _current; }
        }

        /// <summary>
        /// Hold _stateLock through both update and save.
        /// Heartbeats rewrite the whole activation and could erase the secret.
        /// </summary>
        public bool SetFileProtectionSecret(
            byte[] secret,
            long? issuedAtUnixMs,
            long? expiresAtUnixMs,
            int schemeVersion,
            int pbkdf2Iterations)
        {
            if (secret == null || secret.Length != 32)
                throw new ArgumentException("file-protection secret must be 32 bytes", nameof(secret));

            lock (_stateLock)
            {
                if (_current == null) return false;

                _current.DeviceFileProtectionSecret = secret;
                _current.DeviceFileProtectionIssuedAtUnixMs = issuedAtUnixMs;
                _current.DeviceFileProtectionExpiresAtUnixMs = expiresAtUnixMs;
                _current.DeviceFileProtectionSchemeVersion = schemeVersion;
                _current.DeviceFileProtectionPbkdf2Iterations = pbkdf2Iterations;

                try
                {
                    ActivationStore.Save(_current);
                    return true;
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn(
                        $"LicenseService.SetFileProtectionSecret: in-memory updated but disk save failed: {ex.Message}");
                    // Keep the in-memory secret available. A later heartbeat can persist it.
                    return true;
                }
            }
        }

        /// <summary>
        /// If the browser fails, keep listening while the player copies the link.
        /// Never log its loopback state.
        /// </summary>
        public async Task<ActivationResult> ActivateAsync(CancellationToken ct, Action<string> browserNotOpened = null)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(LicenseService));

            Logger.Log.Info("License: starting activation flow.");

            string appUrl = Config.Get("AppUrl", "https://kaption.one") ?? "https://kaption.one";
            string deviceName = GetDeviceName();

            using (var listener = new LoopbackAuthListener())
            {
                string activationUrl;
                try
                {
                    activationUrl = listener.BuildActivationUrl(appUrl, deviceName);
                }
                catch (Exception ex)
                {
                    Logger.Log.Error($"License: could not build activation URL: {ex.Message}");
                    return ActivationResult.Fail(ActivationFailureReason.Unknown,
                        "We couldn't start the sign-in flow. Please try again.");
                }

                // Use the Windows shell to follow the registered HTTP handler.
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = activationUrl,
                        UseShellExecute = true,
                    });
                }
                catch (Exception ex)
                {
                    // Process.Start errors can quote the live sign-in URL.
                    // Keep exception text out of logs.
                    Logger.Log.Warn($"License: could not open browser ({ex.GetType().Name}, 0x{ex.HResult:X8}).");
                    if (browserNotOpened == null)
                        return ActivationResult.Fail(ActivationFailureReason.Unknown, "We couldn't open your browser.");
                    browserNotOpened(activationUrl);
                }

                string deviceActivationJwt;
                try
                {
                    deviceActivationJwt = await listener.WaitForTokenAsync(ActivationTimeout, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Logger.Log.Info("License: activation cancelled by user.");
                    return ActivationResult.Fail(ActivationFailureReason.UserCancelled,
                        "Sign-in was cancelled.");
                }
                catch (TimeoutException ex)
                {
                    Logger.Log.Warn($"License: activation timed out. {ex.Message}");
                    return ActivationResult.Fail(ActivationFailureReason.Timeout,
                        "Sign-in took too long. Please try again.");
                }
                catch (LoopbackAuthException ex)
                {
                    Logger.Log.Warn($"License: loopback auth failed: {ex.Message}");
                    return ActivationResult.Fail(ActivationFailureReason.ProviderError, ex.Message);
                }

                return await CompleteActivationAsync(deviceActivationJwt, deviceName, ct).ConfigureAwait(false);
            }
        }

        private async Task<ActivationResult> CompleteActivationAsync(
            string deviceActivationJwt, string deviceName, CancellationToken ct)
        {
            MachineFingerprintPayload fingerprint;
            try
            {
                var (cpu, mobo, disk) = MachineFingerprint.GetComponentHashesHex();
                fingerprint = new MachineFingerprintPayload(cpu, mobo, disk);
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"License: fingerprint computation failed: {ex.Message}");
                return ActivationResult.Fail(ActivationFailureReason.Unknown,
                    "We couldn't read this device's hardware fingerprint. Please try again.");
            }

            ActivateResponse response;
            try
            {
                response = await _api.ActivateAsync(deviceActivationJwt, fingerprint, deviceName, ct).ConfigureAwait(false);
            }
            catch (ApiUnavailableException ex)
            {
                Logger.Log.Warn($"License: network failure during activate: {ex.Message}");
                if (IsWrongClock(ex)) return ActivationResult.Fail(ActivationFailureReason.WrongClock, ex.Message);
                return ActivationResult.Fail(ActivationFailureReason.NetworkError, ex.Message);
            }
            catch (UnauthorizedException ex)
            {
                Logger.Log.Warn($"License: server rejected activation token: {ex.Message}");
                return ActivationResult.Fail(ActivationFailureReason.ServerRejected,
                    "Your sign-in token was rejected. Please try signing in again.");
            }
            catch (ForbiddenException ex)
            {
                // A 403 accepts the identity but blocks access. Show the server's explanation.
                Logger.Log.Warn($"License: activation forbidden by server: {ex.Message}");
                return ActivationResult.Fail(ActivationFailureReason.ServerRejected, ex.Message);
            }
            catch (ApiValidationException ex) when (
                // Accept both server spellings for the activation limit.
                string.Equals(ex.Error?.Error, "too_many_activations", StringComparison.Ordinal) ||
                string.Equals(ex.Error?.Error, "max_devices_reached", StringComparison.Ordinal))
            {
                Logger.Log.Warn("License: device limit reached.");
                return ActivationResult.Fail(ActivationFailureReason.MaxDevicesReached,
                    ex.Error?.Describe()
                    ?? "You've reached the 3-device limit. Open kaption.one/dashboard and sign out of one device, then try again.");
            }
            catch (ApiValidationException ex)
            {
                Logger.Log.Warn($"License: server validation error during activate: {ex.Error?.Describe() ?? ex.Message}");
                return ActivationResult.Fail(ActivationFailureReason.ServerRejected,
                    ex.Error?.Describe() ?? "The sign-in request was rejected.");
            }
            catch (ApiException ex)
            {
                Logger.Log.Warn($"License: unexpected API exception during activate: {ex.Message}");
                return ActivationResult.Fail(ActivationFailureReason.Unknown, ex.Message);
            }
            catch (OperationCanceledException)
            {
                Logger.Log.Info("License: activation HTTP call cancelled.");
                return ActivationResult.Fail(ActivationFailureReason.UserCancelled, "Sign-in was cancelled.");
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"License: unexpected failure during activate: {ex}");
                return ActivationResult.Fail(ActivationFailureReason.Unknown,
                    "Something went wrong on our end. Please try again in a moment.");
            }

            if (response == null
                || string.IsNullOrEmpty(response.DeviceSessionToken)
                || response.User == null
                || response.ActivationBlob == null)
            {
                Logger.Log.Error("License: server returned incomplete activation response.");
                return ActivationResult.Fail(ActivationFailureReason.Unknown,
                    "Kaption's servers returned an incomplete response. Please try again.");
            }

            // Cached tier and expiry are for display only.
            // The server authorizes each protected request.
            var data = new ActivationData
            {
                UserId = response.User.Id,
                Email = response.User.Email,
                Tier = response.User.Tier,
                EffectiveTier = response.User.EffectiveTier ?? response.User.Tier,
                PaidUntilUnix = response.User.PaidUntil,
                DeviceSessionJwt = response.DeviceSessionToken,
                UserKeyComponent = response.DecodeUserKeyComponent(),
                // Keep the shared download key inside the DPAPI-protected activation.
                DistributionKey = response.DecodeDistributionKey(),
                ActivationId = response.ActivationId,
                // Hard expiry is what gates offline use — soft is just the warn-banner trigger.
                ExpiresAtUnix = response.HardExpiresAt,
                StoredAtUtc = DateTime.UtcNow,
            };

            ClockLooksWrong = false;
            // Save and publish together so a late 401 for the old
            // session cannot delete the new activation.
            lock (_stateLock)
            {
                try
                {
                    ActivationStore.Save(data);
                }
                catch (Exception ex)
                {
                    Logger.Log.Error($"License: could not persist activation: {ex.Message}");
                    // The current session remains valid in memory.
                    // Restarting may require sign-in.
                }
                _current = data;
                LastUserId = data.UserId;
            }
            RaiseStateChanged();

            Logger.Log.Info($"License: activation complete (tier={data.Tier}, expires {data.ExpiresAtUtc:u}).");
            return ActivationResult.Ok(data);
        }

        public void StartHeartbeatTimer()
        {
            if (_disposed) return;

            lock (_stateLock)
            {
                if (_current == null)
                {
                    Logger.Log.Info("License: heartbeat timer not started (no active session).");
                    return;
                }

                if (_heartbeatTimer == null)
                {
                    var interval = GetHeartbeatInterval();
                    // Delay the first network call by 30 seconds to let startup settle.
                    _heartbeatTimer = new Timer(HeartbeatTick, null, TimeSpan.FromSeconds(30), interval);
                    Logger.Log.Info($"License: heartbeat timer started (interval={interval}).");
                }
            }
        }

        /// <summary>
        /// Register once per process for referral credit.
        /// Passing two null callbacks clears the hooks.
        /// </summary>
        public void SetActiveSecondsReporter(Func<int> provider, Action<int> onAcknowledged)
        {
            _activeSecondsProvider = provider;
            _onHeartbeatAcknowledged = onAcknowledged;
        }

        public async Task<bool> RefreshHeartbeatAsync(CancellationToken ct)
        {
            string jwt;
            lock (_stateLock)
            {
                if (_current == null) return false;
                jwt = _current.DeviceSessionJwt;
            }

            // Snapshot before sending so OCR time accrued during the request stays pending.
            int shippedActiveSeconds = 0;
            try
            {
                if (_activeSecondsProvider != null)
                {
                    int s = _activeSecondsProvider();
                    if (s > 0) shippedActiveSeconds = s;
                }
            }
            catch (Exception ex)
            {
                // A broken activity counter must not prevent session renewal.
                Logger.Log.Warn($"License: active-seconds provider threw: {ex.Message}");
                shippedActiveSeconds = 0;
            }

            try
            {
                var resp = await SendHeartbeatAsync(jwt, shippedActiveSeconds, ct).ConfigureAwait(false);
                if (resp == null)
                {
                    Logger.Log.Warn("License: heartbeat returned empty response.");
                    return false;
                }

                DateTime expires;
                lock (_stateLock)
                {
                    if (_current?.DeviceSessionJwt != jwt) return false;
                    // Use hard_expires_at for offline validity.
                    // The soft deadline only triggers a warning.
                    _current.ExpiresAtUnix = resp.HardExpiresAt;
                    // Keep cached display values when an older server omits the tier.
                    if (!string.IsNullOrEmpty(resp.EffectiveTier))
                        _current.EffectiveTier = resp.EffectiveTier;
                    _current.PaidUntilUnix = resp.PaidUntil;
                    // Reset the rollback reference on server confirmation so
                    // correcting a fast clock restores access.
                    _current.StoredAtUtc = DateTime.UtcNow;
                    expires = _current.ExpiresAtUtc;
                    // Immediate expiry after renewal suggests the PC clock is far ahead.
                    ClockLooksWrong = DateTime.UtcNow >= expires;
                    try { ActivationStore.Save(_current); }
                    catch (Exception ex) { Logger.Log.Warn($"License: heartbeat succeeded but save failed: {ex.Message}"); }
                }

                _lastHeartbeatAtUtc = DateTime.UtcNow;
                Logger.Log.Info($"License: heartbeat OK, new expiry {expires:u}.");

                if (shippedActiveSeconds > 0)
                {
                    try { _onHeartbeatAcknowledged?.Invoke(shippedActiveSeconds); }
                    catch (Exception ex) { Logger.Log.Warn($"License: onHeartbeatAcknowledged threw: {ex.Message}"); }
                }

                RaiseStateChanged();
                return true;
            }
            catch (UnauthorizedException ex)
            {
                ClockLooksWrong = false;
                ReportRemoteRevocation($"heartbeat 401: {ex.Message}", jwt);
                return false;
            }
            catch (ApiUnavailableException ex)
            {
                bool clock = IsWrongClock(ex);
                Logger.Log.Warn($"License: heartbeat network error (will retry){(clock ? ", the date on this PC looks wrong" : "")}: {ex.Message}");
                if (clock != ClockLooksWrong)
                {
                    ClockLooksWrong = clock;
                    RaiseStateChanged();
                }
                return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"License: unexpected heartbeat failure: {ex.Message}");
                return false;
            }
        }

        // Send usage counts only with player consent.
        internal UsageCounters Usage { get; init; } = UsageCounters.Default;

        /// <summary>The play statistics that wait for the player's account.</summary>
        internal AccountDays Days { get; init; } = AccountDays.Default;

        // Restore counts only when the server stored nothing or could not have received them.
        private async Task<HeartbeatResponse> SendHeartbeatAsync(string jwt, int activeSeconds, CancellationToken ct)
        {
            // Taking a batch writes a small file, and a start asks from the UI thread.
            UsageBatch batch = null;
            try { if (Usage.On) batch = await Task.Run(Usage.Take, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { Logger.Log.Warn($"Usage counts: not sent, the licence call goes on without them ({ex.GetType().Name})."); }
            var (account, days) = await TakeDaysAsync(jwt).ConfigureAwait(false);
            HeartbeatResponse answer = null;
            bool mayHaveLeft = false;
            try
            {
                return answer = await _api.HeartbeatAsync(
                    jwt, ct, activeSeconds > 0 ? activeSeconds : null, batch?.Payload, left => mayHaveLeft = left,
                    () => days != null && Days.Allows(account) ? days.Days : null).ConfigureAwait(false);
            }
            finally
            {
                Usage.Settle(batch, notStored: !mayHaveLeft || answer is { AnsweredFirstAttempt: true, UsageOk: false });
                SettleDays(account, days, answer);
            }
        }

        /// <summary>The account this call is for and its waiting days. Whatever goes wrong here, the licence call goes on without them.</summary>
        private async Task<(string Account, AccountDays.Batch Days)> TakeDaysAsync(string jwt)
        {
            string account, device;
            lock (_stateLock)
            {
                if (_current == null || _current.DeviceSessionJwt != jwt) return default;
                (account, device) = (_current.UserId, _current.ActivationId);
            }
            try
            {
                var today = DateOnly.FromDateTime(DateTime.Now);
                return (account, await Task.Run(() => Days.Take(account, device, today), CancellationToken.None).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Play statistics: not sent, the licence call goes on without them ({ex.GetType().Name}).");
                return (account, null);
            }
        }

        private void SettleDays(string account, AccountDays.Batch days, HeartbeatResponse answer)
        {
            try
            {
                if (answer != null) Days.Answered(account, days, answer.PlayStats, answer.DaysOk);
            }
            catch (Exception ex) { Logger.Log.Warn($"Play statistics: the answer was not kept ({ex.GetType().Name})."); }
        }

        /// <summary>Privileged actions may reuse a recent successful heartbeat.</summary>
        public async Task<bool> EnsureFreshAsync(TimeSpan maxAge, CancellationToken ct)
        {
            if (_disposed) return false;

            // An unlocked read can at worst cause an extra rate-limited heartbeat.
            if (AnsweredWithin(maxAge)) return true;

            try { await _ensureFreshGate.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
            try
            {
                // Re-check under the gate — another caller may have refreshed
                // while we were waiting.
                if (AnsweredWithin(maxAge)) return true;

                return await RefreshHeartbeatAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                try { _ensureFreshGate.Release(); } catch { /* disposed */ }
            }
        }

        // A future timestamp after a clock correction has
        // unknown age and cannot establish freshness.
        private bool AnsweredWithin(TimeSpan maxAge)
        {
            var age = DateTime.UtcNow - _lastHeartbeatAtUtc;
            return age >= TimeSpan.Zero && age < maxAge;
        }

        /// <summary>
        /// Let the server decide a locally expired session.
        /// A timeout leaves the stored sign-in unchanged.
        /// </summary>
        public async Task<bool> ConfirmSessionAsync(TimeSpan limit)
        {
            using var cts = new CancellationTokenSource(limit);
            await EnsureFreshAsync(TimeSpan.Zero, cts.Token).ConfigureAwait(false);
            return IsActivated;
        }

        // .NET reports certificate date problems as NotTimeValid in the exception text.
        internal static bool IsWrongClock(Exception ex)
        {
            for (; ex != null; ex = ex.InnerException)
                if (ex is System.Security.Authentication.AuthenticationException && ex.Message.Contains("NotTimeValid", StringComparison.Ordinal)) return true;
            return false;
        }

        private async void HeartbeatTick(object state)
        {
            // Bound each thread pool callback so a hung request
            // cannot overlap later heartbeats.
            bool ok = false;
            using (var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
            {
                try
                {
                    ok = await RefreshHeartbeatAsync(cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Keep exceptions from escaping the timer thread.
                    Logger.Log.Warn($"License: heartbeat tick swallowed exception: {ex.Message}");
                }
            }

            // Retry transient outages promptly while the session still exists.
            if (ok)
            {
                if (Interlocked.Exchange(ref _consecutiveHeartbeatFailures, 0) > 0)
                    Logger.Log.Info("License: heartbeat recovered.");
                return;
            }

            bool hasSession;
            lock (_stateLock) { hasSession = _current != null; }
            if (!hasSession) return;

            int failures = Interlocked.Increment(ref _consecutiveHeartbeatFailures);
            TimeSpan? retryIn = null;
            switch (failures)
            {
                case 1: retryIn = TimeSpan.FromMinutes(5);  break;
                case 2: retryIn = TimeSpan.FromMinutes(15); break;
                case 3: retryIn = TimeSpan.FromMinutes(30); break;
                // Stop logging fast retries once normal scheduling resumes.
            }
            if (retryIn.HasValue)
            {
                Logger.Log.Warn(
                    $"License: heartbeat transient failure #{failures} — retrying in {retryIn.Value}.");
                // Preserve the timer period so a successful retry restores the usual interval.
                var interval = GetHeartbeatInterval();
                Timer t;
                lock (_stateLock) { t = _heartbeatTimer; }
                try { t?.Change(retryIn.Value, interval); }
                catch (ObjectDisposedException) { /* app shutting down */ }
            }
        }

        private static TimeSpan GetHeartbeatInterval()
        {
            int hours = Config.Get("HeartbeatHours", (int)DefaultHeartbeatInterval.TotalHours);
            if (hours <= 0) hours = 6;
            if (hours > 72) hours = 72;
            return TimeSpan.FromHours(hours);
        }

        /// <summary>
        /// Sign-out is local. The server has no logout endpoint and
        /// the token remains valid until expiry.
        /// </summary>
        public void SignOut()
        {
            Logger.Log.Info("License: sign-out requested.");
            lock (_stateLock) { _current = null; }
            try { ActivationStore.Clear(); }
            catch (Exception ex) { Logger.Log.Warn($"License: sign-out clear failed: {ex.Message}"); }

            StopHeartbeatTimer();

            RaiseStateChanged();
        }

        private void StopHeartbeatTimer()
        {
            Timer t;
            lock (_stateLock)
            {
                t = _heartbeatTimer;
                _heartbeatTimer = null;
            }
            if (t != null)
            {
                try { t.Dispose(); }
                catch (Exception ex) { Logger.Log.Warn($"License: heartbeat dispose failed: {ex.Message}"); }
            }
        }

        private static string GetDeviceName()
        {
            try
            {
                string host = Environment.MachineName;
                if (string.IsNullOrWhiteSpace(host)) host = "unknown-device";
                if (host.Length > 64) host = host.Substring(0, 64);
                return host;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"License: could not read hostname: {ex.Message}");
                return "unknown-device";
            }
        }

        /// <summary>
        /// A delayed 401 may clear only the sign-in that made the request.
        /// Preserve any newer session.
        /// </summary>
        public bool ReportRemoteRevocation(string reason, string refusedJwt)
        {
            if (_disposed) return false;
            lock (_stateLock)
            {
                if (_current == null || !string.Equals(_current.DeviceSessionJwt, refusedJwt, StringComparison.Ordinal)) return false;
                _current = null;
                try { ActivationStore.Clear(); }
                catch (Exception ex) { Logger.Log.Warn($"License: could not clear the refused sign-in: {ex.Message}"); }
            }
            Logger.Log.Warn($"License: the server refused the sign-in ({reason ?? "(no reason)"}); it is forgotten on this PC.");
            StopHeartbeatTimer();
            RaiseStateChanged();
            return true;
        }

        private void RaiseStateChanged()
        {
            var handler = ActivationStateChanged;
            if (handler == null) return;

            var app = Application.Current;
            if (app != null && app.Dispatcher != null && !app.Dispatcher.CheckAccess())
            {
                try
                {
                    app.Dispatcher.BeginInvoke((Action)(() => SafeInvoke(handler)));
                    return;
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"License: dispatcher marshal failed: {ex.Message}");
                }
            }
            SafeInvoke(handler);
        }

        private void SafeInvoke(EventHandler handler)
        {
            try { handler.Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { Logger.Log.Warn($"License: ActivationStateChanged subscriber threw: {ex.Message}"); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            StopHeartbeatTimer();
        }
    }
}
