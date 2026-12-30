using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Network;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Community
{
    public static class CommunitySync
    {
        public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(30);

        public static TimeSpan RetryDelay(int failures) =>
            TimeSpan.FromMinutes(Math.Min(120, 5 * Math.Pow(2, Math.Max(0, Math.Min(failures, 8) - 1))));

        private static readonly Func<string> AppSession = () => App.LicenseService?.CurrentActivation?.DeviceSessionJwt;

        private enum Outcome { Applied, NotOffered, Failed }

        // Read cached fixes on a worker alongside dictionary sync. Keep them available offline.
        public static Task SyncAsync(string sessionJwt, string game, string language, CancellationToken ct) =>
            Task.Run(() => SyncCoreAsync(sessionJwt, game, language, ct));

        private static async Task SyncCoreAsync(string sessionJwt, string game, string language, CancellationToken ct)
        {
            try
            {
                // First, so queued fixes start their retry timer even when this sync fails.
                SuggestionSubmitter.Shared.Kick();
                var layers = TranslationLayerRegistry.For(game, language);
                if (string.IsNullOrEmpty(sessionJwt) || !Offered(layers) ||
                    !layers.TryBeginOverlayFetch(DateTime.UtcNow, force: true, RefreshInterval)) return;
                await RunClaimedAsync(new KaptionApiClient(), sessionJwt, layers, retryLater: true, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Community fixes: sync step failed: {ex.Message}");
            }
        }

        // A game or language switch can require a refresh even after startup.
        public static void RefreshIfStale(TranslationLayers layers, Func<string> session)
        {
            if (layers == null || !Offered(layers)) return;
            string jwt = session?.Invoke();
            if (string.IsNullOrEmpty(jwt) || !layers.TryBeginOverlayFetch(DateTime.UtcNow, force: false, RefreshInterval)) return;
            _ = Task.Run(async () =>
            {
                try { await RunClaimedAsync(new KaptionApiClient(), jwt, layers, retryLater: true, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { Logger.Log.Warn($"Community fixes: refresh failed: {ex.Message}"); }
            });
        }

        // Fetch changes since the cached cursor. Keep the existing overlay if a request fails.
        public static async Task<int> RefreshOverlayAsync(ICommunityApi api, string sessionJwt, TranslationLayers layers, CancellationToken ct)
        {
            if (api == null || layers == null || string.IsNullOrEmpty(sessionJwt) || !Offered(layers)) return 0;
            if (!layers.TryBeginOverlayFetch(DateTime.UtcNow, force: true, RefreshInterval)) return 0;
            return (await RunClaimedAsync(api, sessionJwt, layers, retryLater: false, ct).ConfigureAwait(false)).Changed;
        }

        // The server keeps an overlay only where it reviews fixes; anywhere else the request would be a 400.
        private static bool Offered(TranslationLayers layers) => SuggestionRules.TakesSuggestions(layers.WireGame, layers.Lang);

        // Always release the claim and reschedule transient failures.
        private static async Task<(Outcome Outcome, int Changed)> RunClaimedAsync(
            ICommunityApi api, string jwt, TranslationLayers layers, bool retryLater, CancellationToken ct)
        {
            var result = (Outcome.Failed, 0);
            try
            {
                result = await FetchAsync(api, jwt, layers, ct).ConfigureAwait(false);
            }
            finally
            {
                bool failed = result.Item1 == Outcome.Failed;
                int failures = layers.EndOverlayFetch(DateTime.UtcNow, failed, failed ? RetryDelay(failures: 1) : RefreshInterval);
                if (failed && retryLater && !ct.IsCancellationRequested)
                {
                    var delay = RetryDelay(failures);
                    _ = Task.Delay(delay).ContinueWith(_ => RefreshIfStale(layers, AppSession), TaskScheduler.Default);
                }
            }
            return result;
        }

        private static async Task<(Outcome, int)> FetchAsync(ICommunityApi api, string sessionJwt, TranslationLayers layers, CancellationToken ct)
        {
            layers.EnsureLoaded();
            CommunityOverlayPage page;
            try
            {
                page = await api.GetCommunityOverlayAsync(sessionJwt, layers.WireGame, layers.Lang, layers.CommunitySince, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (ApiValidationException ex) when ((int)ex.StatusCode == 404 || (int)ex.StatusCode == 400)
            {
                // 404: route not live yet. 400: this game or language takes no community fixes.
                Logger.Log.Info($"Community fixes for {layers.WireGame}/{layers.Lang}: none offered (HTTP {(int)ex.StatusCode}); keeping the cache.");
                return (Outcome.NotOffered, 0);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Community fixes for {layers.WireGame}/{layers.Lang} not refreshed ({ex.GetType().Name}: {ex.Message}); keeping the cache.");
                return (Outcome.Failed, 0);
            }

            try
            {
                int changed = layers.ApplyOverlay(page);
                Logger.Log.Info($"Community fixes for {layers.WireGame}/{layers.Lang}: {page.Entries.Count} received" +
                                $"{(page.Full ? " (full set)" : "")}, {changed} lines changed, {layers.CommunityCount} in use.");
                return (Outcome.Applied, changed);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Logger.Log.Warn($"Community fixes for {layers.WireGame}/{layers.Lang} could not be saved: {ex.Message}");
                return (Outcome.Failed, 0);
            }
        }
    }
}
