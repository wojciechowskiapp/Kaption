using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Network;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Community
{
    public enum SendOutcome
    {
        Sent,
        RetryLater,
        Rejected,
        OtherAccount,
    }

    public readonly struct SendResult
    {
        public SendResult(SendOutcome outcome, string error = null, TimeSpan? notBefore = null)
        {
            Outcome = outcome;
            Error = error ?? "";
            NotBefore = notBefore;
        }

        public SendOutcome Outcome { get; }
        public string Error { get; }
        public TimeSpan? NotBefore { get; }

        public static SendResult Sent => new SendResult(SendOutcome.Sent);
    }

    public interface ISuggestionSender
    {
        string AccountId => "";
        Task<SendResult> SendAsync(PendingSuggestion suggestion, CancellationToken ct);
    }

    public sealed class ApiSuggestionSender : ISuggestionSender
    {
        private readonly ICommunityApi _api;
        private readonly Func<(string Account, string Jwt)> _session;

        public ApiSuggestionSender(ICommunityApi api, Func<(string Account, string Jwt)> session)
        {
            _api = api ?? throw new ArgumentNullException(nameof(api));
            _session = session ?? throw new ArgumentNullException(nameof(session));
        }

        public string AccountId => _session().Account is { Length: > 0 } id ? id : null;

        public async Task<SendResult> SendAsync(PendingSuggestion suggestion, CancellationToken ct)
        {
            var (account, jwt) = _session();
            if (!suggestion.ForAccount(account)) return new(SendOutcome.OtherAccount);
            if (string.IsNullOrEmpty(jwt)) return new SendResult(SendOutcome.RetryLater, "not signed in");
            try
            {
                await _api.SubmitSuggestionAsync(jwt, CommunitySuggestionRequest.From(suggestion), ct).ConfigureAwait(false);
                return SendResult.Sent;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Classify(ex);
            }
        }

        // Treat 409 as delivered. Drop 400, 403, 413 and 422 refusals.
        // Retry session, rollout (404), timeout, rate limit, network and server failures.
        public static SendResult Classify(Exception ex)
        {
            switch (ex)
            {
                case ApiValidationException v:
                    int code = (int)v.StatusCode;
                    if (code == (int)HttpStatusCode.Conflict) return SendResult.Sent;
                    if (code == 429) return new SendResult(SendOutcome.RetryLater, "HTTP 429", TimeSpan.FromMinutes(15));
                    if (code == 400 || code == 413 || code == 422) return new SendResult(SendOutcome.Rejected, $"HTTP {code}: {v.Message}");
                    return new SendResult(SendOutcome.RetryLater, $"HTTP {code}");
                case ForbiddenException f:
                    return new SendResult(SendOutcome.Rejected, "HTTP 403: " + f.Message);
                case UnauthorizedException _:
                    return new SendResult(SendOutcome.RetryLater, "HTTP 401");
                case RateLimitedException r:
                    return new SendResult(SendOutcome.RetryLater, "rate limited", r.RetryAfter);
                case ApiUnavailableException _:
                    return new SendResult(SendOutcome.RetryLater, "offline or server error");
                case OperationCanceledException _:
                    return new SendResult(SendOutcome.RetryLater, "timed out");
                default:
                    return new SendResult(SendOutcome.RetryLater, ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    // Pause this account after one retryable failure so an offline client tries only once per delay.
    public sealed class SuggestionSubmitter
    {
        private static readonly Lazy<SuggestionSubmitter> SharedValue = new Lazy<SuggestionSubmitter>(() =>
            new SuggestionSubmitter(
                new SuggestionQueue(Path.Combine(TranslationLayerRegistry.DataRoot, "community-queue.json")),
                new ApiSuggestionSender(new KaptionApiClient(), () =>
                {
                    var activation = App.LicenseService?.CurrentActivation;
                    return (activation?.UserId, activation?.DeviceSessionJwt);
                }),
                scheduleRetries: true, lastAccount: () => App.LicenseService?.LastUserId));

        public static SuggestionSubmitter Shared => SharedValue.Value;

        internal static void SaveAtExit()
        {
            if (SharedValue.IsValueCreated) Shared._queue.SaveIfOwed();
        }

        private static readonly TimeSpan MinTimer = TimeSpan.FromSeconds(5);

        private readonly SuggestionQueue _queue;
        private readonly ISuggestionSender _sender;
        private readonly Func<DateTimeOffset> _clock;
        private readonly bool _scheduleRetries;
        private readonly Func<string> _lastAccount;
        private readonly SemaphoreSlim _flushGate = new SemaphoreSlim(1, 1);
        private readonly object _timerGate = new object();
        private Timer _timer;
        private int _again;

        public SuggestionSubmitter(SuggestionQueue queue, ISuggestionSender sender, bool scheduleRetries,
            Func<DateTimeOffset> clock = null, Func<string> lastAccount = null)
        {
            _lastAccount = lastAccount;
            _queue = queue ?? throw new ArgumentNullException(nameof(queue));
            _sender = sender ?? throw new ArgumentNullException(nameof(sender));
            _scheduleRetries = scheduleRetries;
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public SuggestionQueue Queue => _queue;
        internal string AccountId => _sender.AccountId;

        /// <summary>Whose fixes are written here now: after the server ended a session, still its player's, until somebody signs in.</summary>
        internal string Author => AccountId is { Length: > 0 } id ? id : _lastAccount?.Invoke() ?? "";

        /// <summary>Raised after a pass that changed the queue (any thread).</summary>
        public event EventHandler QueueChanged;

        /// <summary>Queues the fix (on disk first) and starts a send in the background. Never blocks on the network.</summary>
        public void Submit(PendingSuggestion suggestion)
        {
            if (string.IsNullOrEmpty(suggestion.AccountId)) suggestion = suggestion with { AccountId = Author };
            _queue.Enqueue(suggestion);
            OnQueueChanged();
            Kick();
        }

        /// <summary>Removes the player's own version of a line and takes back its suggestion if it still waits.</summary>
        internal static void RemoveFix(TranslationLayers layers, SuggestionSubmitter submitter, string enKey)
        {
            layers.EnsureLoaded();
            var fix = layers.UserFixes.FirstOrDefault(f => f.En == (enKey ?? "").Trim());
            // First the queue: a fix the player no longer sees must not be sent after all.
            if (fix?.SuggestionId.Length > 0 && submitter?._queue.Withdraw(fix.SuggestionId) == true) submitter.OnQueueChanged();
            layers.RemoveUserFix(enKey);
        }

        // Coalesce concurrent requests into one extra pass.
        public void Kick()
        {
            _ = Task.Run(async () =>
            {
                try { await FlushAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { Logger.Log.Warn($"Fix suggestions: send pass failed: {ex.Message}"); }
            });
        }

        public async Task<int> FlushAsync(CancellationToken ct)
        {
            int sent = 0;
            while (true)
            {
                if (!await _flushGate.WaitAsync(0, ct).ConfigureAwait(false))
                {
                    Interlocked.Exchange(ref _again, 1);
                    return sent;
                }
                try
                {
                    Interlocked.Exchange(ref _again, 0);
                    sent += await SendDueAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _flushGate.Release();
                }
                // Checked after the release, so a request that came in while finishing is never lost.
                if (Interlocked.Exchange(ref _again, 0) == 0) break;
            }
            ScheduleNext();
            return sent;
        }

        private async Task<int> SendDueAsync(CancellationToken ct)
        {
            int sent = 0;
            bool changed = false;
            foreach (var item in _queue.Due())
            {
                ct.ThrowIfCancellationRequested();
                string account = AccountId;
                if (!item.ForAccount(account) || !_queue.Contains(item.Id)) continue;
                SendResult result;
                try
                {
                    result = await _sender.SendAsync(item, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    result = ApiSuggestionSender.Classify(ex);
                }

                if (result.Outcome == SendOutcome.OtherAccount) continue;
                changed = true;
                if (result.Outcome == SendOutcome.Sent)
                {
                    _queue.Complete(item.Id);
                    sent++;
                }
                else if (result.Outcome == SendOutcome.Rejected)
                {
                    _queue.Drop(item.Id, result.Error);
                }
                else
                {
                    var next = _queue.Retry(item.Id, result.Error, result.NotBefore);
                    _queue.DeferAll(next, account);
                    Logger.Log.Info($"Fix suggestions: will try again at {next.ToLocalTime():HH:mm} ({result.Error}).");
                    break;
                }
            }
            if (sent > 0) Logger.Log.Info($"Fix suggestions: {sent} sent for review.");
            Usage.UsageCounters.Default.Add(Usage.UsageItems.FixSent, sent);
            if (changed) OnQueueChanged();
            return sent;
        }

        private void ScheduleNext()
        {
            if (!_scheduleRetries) return;
            var due = _queue.NextDue(AccountId);
            if (due == null) return;
            var delay = due.Value - _clock();
            if (delay < MinTimer) delay = MinTimer;
            if (delay > SuggestionQueue.MaxRetry) delay = SuggestionQueue.MaxRetry;
            lock (_timerGate)
            {
                _timer ??= new Timer(_ => Kick());
                _timer.Change(delay, Timeout.InfiniteTimeSpan);
            }
        }

        private void OnQueueChanged()
        {
            try { QueueChanged?.Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { Logger.Log.Warn($"Fix suggestions: a queue listener threw: {ex.Message}"); }
        }
    }
}
