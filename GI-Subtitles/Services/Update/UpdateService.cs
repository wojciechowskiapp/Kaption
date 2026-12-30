using System;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Usage;
using Velopack;

namespace GI_Subtitles.Services.Update
{
    public enum UpdateStatus
    {
        NoUpdate,

        Available,
    }

    public sealed class UpdateReleaseInfo
    {
        public string Version { get; internal set; }

        public string ReleaseNotesUrl { get; internal set; }
    }

    public sealed class UpdateCheckResult
    {
        public UpdateStatus Status { get; internal set; }
        public UpdateReleaseInfo Info { get; internal set; }
        public Version LocalVersion { get; internal set; }
        public Version RemoteVersion { get; internal set; }

        /// <summary>
        /// NoUpdate can also mean the feed was unavailable.
        /// A failed startup gets one more check in that case.
        /// </summary>
        public bool CheckFailed { get; internal set; }

        /// <summary>
        /// A checksum failure blocks this published package until a newer version is offered.
        /// </summary>
        public bool PackageCorrupt { get; internal set; }

        internal static UpdateCheckResult None(Version local) => new() { Status = UpdateStatus.NoUpdate, LocalVersion = local };

        internal static UpdateCheckResult Failed(Version local) => new() { Status = UpdateStatus.NoUpdate, LocalVersion = local, CheckFailed = true };

        internal static UpdateCheckResult ForTest(string version) => new()
        {
            Status = UpdateStatus.Available,
            Info = new UpdateReleaseInfo { Version = version },
            RemoteVersion = Version.TryParse(version, out var v) ? v : null,
        };

        // Pass the same UpdateInfo instance through download and install.
        // Velopack uses its identity.
        internal UpdateInfo VelopackInfo { get; set; }
    }

    // Velopack handles package verification, delta reconstruction
    // and atomic replacement using the R2 feed.
    public sealed class UpdateService : IAppUpdater
    {
        // Keep the trailing slash because Velopack appends
        // releases.{channel}.json to the configured URL.
        private const string DefaultFeedUrl = "https://files.kaption.one/releases/stable/";

        private readonly string _feedUrl;
        private UpdateManager _manager;

        public UpdateService()
        {
            _feedUrl = Config.Get("UpdateFeedUrl", DefaultFeedUrl);
            if (string.IsNullOrWhiteSpace(_feedUrl))
                _feedUrl = DefaultFeedUrl;
        }

        // Defer manager construction until the first check because
        // the locator walks the install folder.
        private UpdateManager GetOrCreateManager()
        {
            if (_manager != null) return _manager;
            _manager = new UpdateManager(_feedUrl);
            return _manager;
        }

        /// <summary>
        /// Only Velopack installations and its portable zip can self-update. Check this locally.
        /// </summary>
        public bool IsInstalled
        {
            get
            {
                try { return GetOrCreateManager().IsInstalled; }
                catch (Exception ex)
                {
                    Logger.Log.Info($"Update: no Velopack install detected ({ex.Message}).");
                    return false;
                }
            }
        }

        private static long _currentAt = long.MinValue;

        // The start looks for an update itself, moments before the background check.
        private static readonly TimeSpan CurrentReuse = TimeSpan.FromMinutes(1);

        internal static bool JustFoundCurrent => _currentAt != long.MinValue && Environment.TickCount64 - _currentAt < CurrentReuse.TotalMilliseconds;

        /// <summary>Keep offline failures out of the update banner.</summary>
        public async Task<UpdateCheckResult> CheckAsync(CancellationToken ct)
        {
            var result = new UpdateCheckResult
            {
                Status = UpdateStatus.NoUpdate,
                LocalVersion = GetLocalVersion(),
            };

            UpdateManager mgr;
            try
            {
                mgr = GetOrCreateManager();
            }
            catch (Exception ex)
            {
                // Unpackaged development builds can lack the layout Velopack expects.
                Logger.Log.Info($"Update check skipped: no Velopack install detected ({ex.Message}).");
                return result;
            }

            if (!mgr.IsInstalled)
            {
                Logger.Log.Info("Update check skipped: app not running from a Velopack install.");
                return result;
            }

            UpdateInfo info;
            try
            {
                info = await mgr.CheckForUpdatesAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Log.Info($"Update check failed: {ex.Message}");
                result.CheckFailed = true;
                return result;
            }

            if (info == null || info.TargetFullRelease == null)
            {
                Logger.Log.Info($"Update check: local {result.LocalVersion} is current.");
                _currentAt = Environment.TickCount64;
                return result;
            }

            result.VelopackInfo = info;
            result.RemoteVersion = TryVersion(info.TargetFullRelease.Version?.ToString());
            result.Info = new UpdateReleaseInfo
            {
                Version = info.TargetFullRelease.Version?.ToString(),
                // The dialog displays plain text.
                // Request the latest release notes in Polish followed by English.
                ReleaseNotesUrl = "https://kaption.one/changelog.txt",
            };
            result.Status = UpdateStatus.Available;

            Logger.Log.Info(
                $"Update check: local {result.LocalVersion} → remote {result.RemoteVersion} available " +
                $"(delta={info.DeltasToTarget?.Length ?? 0}).");
            return result;
        }

        /// <summary>Remind me later suppresses this version's banner for 24 hours.</summary>
        public bool ShouldNag(UpdateCheckResult result)
        {
            if (result == null) return false;
            if (result.Status == UpdateStatus.NoUpdate) return false;

            string skipped = Config.Get<string>("UpdateSkippedVersion", null);
            // Use a long default to avoid inferring a 32-bit Unix timestamp.
            long skippedAt = Config.Get<long>("UpdateSkippedAtUnix", 0L);

            if (string.IsNullOrEmpty(skipped) || skippedAt == 0)
                return true;

            // A newer release supersedes the player's earlier deferral.
            if (!string.Equals(skipped, result.Info?.Version, StringComparison.Ordinal))
                return true;

            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long elapsed = nowUnix - skippedAt;
            const long oneDaySeconds = 24L * 60L * 60L;

            return elapsed >= oneDaySeconds;
        }

        public bool IsDeferred(UpdateCheckResult result) => result?.Status == UpdateStatus.Available && !ShouldNag(result);

        public void RememberSkipped(UpdateCheckResult result)
        {
            if (result?.Info?.Version == null) return;
            try
            {
                Config.Set("UpdateSkippedVersion", result.Info.Version);
                Config.Set("UpdateSkippedAtUnix", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                UsageCounters.Default.Add(UsageItems.UpdateSkipped);
                Logger.Log.Info($"Update {result.Info.Version} marked as skipped for 24h.");
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Could not persist update skip: {ex.Message}");
            }
        }

        public async Task<bool> DownloadAsync(
            UpdateCheckResult result,
            IProgress<double> progress,
            CancellationToken ct)
        {
            if (result?.VelopackInfo == null)
                throw new ArgumentException("UpdateCheckResult has no pending Velopack update.", nameof(result));

            UpdateManager mgr;
            try
            {
                mgr = GetOrCreateManager();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Download failed: update manager unavailable ({ex.Message}).");
                return false;
            }

            // Velopack reports 0–100 while the UI expects 0–1.
            Action<int> velopackProgress = null;
            if (progress != null)
            {
                velopackProgress = pct =>
                {
                    double normalised = pct / 100.0;
                    if (normalised < 0.0) normalised = 0.0;
                    if (normalised > 1.0) normalised = 1.0;
                    progress.Report(normalised);
                };
            }

            Logger.Log.Info(
                $"Downloading update to {result.Info?.Version} via Velopack " +
                $"(delta chain={result.VelopackInfo.DeltasToTarget?.Length ?? 0}).");

            try
            {
                await mgr.DownloadUpdatesAsync(result.VelopackInfo, velopackProgress, ct)
                    .ConfigureAwait(false);
                progress?.Report(1.0);
                Logger.Log.Info($"Update {result.Info?.Version} downloaded and staged.");
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Velopack.Exceptions.ChecksumFailedException ex)
            {
                // Repeated checksum failures need investigation because
                // every copy of the package can fail.
                result.PackageCorrupt = true;
                Logger.Log.Error($"Update {result.Info?.Version}: the downloaded package failed its checksum: {ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                // A dropped connection or full disk needs a local warning only.
                Logger.Log.Warn($"Update {result.Info?.Version} download failed: {ex}");
                return false;
            }
        }

        /// <summary>
        /// The updater waits for this process to exit before replacing files. Forward only an existing --tray argument.
        /// If the restart call returns successfully, shut down immediately.
        /// </summary>
        public bool VerifyAndInstall(UpdateCheckResult result, string[] restartArgs = null)
        {
            if (result?.VelopackInfo == null)
                throw new ArgumentException("UpdateCheckResult has no pending Velopack update.", nameof(result));

            UpdateManager mgr;
            try
            {
                mgr = GetOrCreateManager();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Install failed: update manager unavailable ({ex.Message}).");
                return false;
            }

            try
            {
                // Log first because Velopack 1.x can exit the process inside this call.
                Logger.Log.Info($"Update {result.Info?.Version} install+restart requested.");
                UsageCounters.Default.Add(UsageItems.UpdateInstalled);
                UsageCounters.Default.Save();
                mgr.ApplyUpdatesAndRestart(result.VelopackInfo, restartArgs);
                return true;
            }
            catch (Exception ex)
            {
                // A file lock or antivirus refusal can block installation.
                // Let startup continue.
                Logger.Log.Warn($"ApplyUpdatesAndRestart failed: {ex}");
                return false;
            }
        }

        private static Version GetLocalVersion()
        {
            try
            {
                return System.Reflection.Assembly.GetExecutingAssembly().GetName().Version
                       ?? new Version(0, 0, 0, 0);
            }
            catch
            {
                return new Version(0, 0, 0, 0);
            }
        }

        // Velopack versions may include prerelease and build suffixes.
        // Use 0.0.0.0 for an unreadable version.
        private static Version TryVersion(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return new Version(0, 0, 0, 0);
            int cut = s.IndexOfAny(new[] { '-', '+' });
            if (cut > 0) s = s.Substring(0, cut);
            return Version.TryParse(s.Trim(), out var v) ? v : new Version(0, 0, 0, 0);
        }
    }
}
