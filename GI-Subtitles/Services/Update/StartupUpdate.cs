using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;

namespace GI_Subtitles.Services.Update
{
    public interface IAppUpdater
    {
        /// <summary>Determine installation from local files, even when offline.</summary>
        bool IsInstalled { get; }

        Task<UpdateCheckResult> CheckAsync(CancellationToken ct);

        Task<bool> DownloadAsync(UpdateCheckResult result, IProgress<double> progress, CancellationToken ct);

        /// <summary>Deferral applies to this version for one day.</summary>
        bool IsDeferred(UpdateCheckResult result);

        /// <summary>Applies and restarts; in the app Velopack ends this process inside the call.</summary>
        bool VerifyAndInstall(UpdateCheckResult result, string[] restartArgs = null);
    }

    /// <summary>Progress ranges from 0 to 1. Skip cancels the download.</summary>
    public delegate Task<bool> StartupDownload(IProgress<double> progress, CancellationToken skip);

    public enum DownloadUiResult { Completed, Failed, Skipped }

    public interface IStartupUpdateUi
    {
        DownloadUiResult Download(string version, StartupDownload download, StartupUpdateOptions options);
    }

    public enum StartupUpdateOutcome
    {
        /// <summary>A failure before the check still qualifies for repair.</summary>
        NotRun,
        Skipped,
        NoUpdate,
        TimedOut,
        CheckFailed,
        /// <summary>
        /// Do not restart twice in a row if the previous update left the old version running.
        /// </summary>
        AlreadyTried,
        /// <summary>
        /// Startup failure overrides deferral because the release may repair it.
        /// </summary>
        Deferred,
        PlayerSkipped,
        DownloadFailed,
        ApplyFailed,
        Restarting,
    }

    /// <summary>
    /// Count the check budget from the start of the background
    /// probe, including time spent on other setup.
    /// </summary>
    public sealed record StartupUpdateOptions(TimeSpan CheckBudget, TimeSpan SkipAfter, TimeSpan DownloadBound, TimeSpan StopGrace)
    {
        /// <summary>
        /// A healthy feed takes under 1 s. Allow 5 s and offer Skip after 8 s, when most deltas have finished.
        /// Allow 10 min for 150 MB at 2 Mbit/s and 10 s for Velopack to notice cancellation between reads.
        /// </summary>
        public static StartupUpdateOptions Default { get; } =
            new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(8), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(10));
    }

    /// <summary>Attempt files without Kind describe an apply attempt.</summary>
    public sealed record UpdateAttempt(string Target, string From, long AtUnix, string Kind = null)
    {
        public const string Apply = "apply", Download = "download", Broken = "broken";
    }

    /// <summary>
    /// Keep restart protection outside Config.json so locked or
    /// unreadable settings cannot disable it.
    /// </summary>
    public sealed class UpdateAttemptStore
    {
        public const string FileName = "update-at-start.json";
        private readonly string _path;

        public UpdateAttemptStore(string path) => _path = path;

        public UpdateAttempt Load()
        {
            try
            {
                if (!File.Exists(_path)) return null;
                var attempt = JsonSerializer.Deserialize<UpdateAttempt>(File.ReadAllText(_path));
                return string.IsNullOrEmpty(attempt?.Target) || string.IsNullOrEmpty(attempt.From) ? null : attempt;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Update at start: the attempt file is unreadable, ignored: {ex.Message}");
                return null;
            }
        }

        /// <summary>False when the file could not be written: then no unattended restart may follow.</summary>
        public bool Save(string target, string from, string kind = UpdateAttempt.Apply)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path) ?? ".");
                File.WriteAllText(_path, JsonSerializer.Serialize(
                    new UpdateAttempt(target, from, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), kind)));
                return true;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Update at start: could not write the attempt file: {ex.Message}");
                return false;
            }
        }

        public void Clear()
        {
            try { if (File.Exists(_path)) File.Delete(_path); }
            catch (Exception ex) { Logger.Log.Warn($"Update at start: could not clear the attempt file: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Once skipped or timed out, a late download cannot install this launch. Grace only lets Velopack release
    /// the update lock within the original time limit.
    /// </summary>
    public static class StartupUpdateWindowLogic
    {
        public static async Task<DownloadUiResult> RunAsync(StartupDownload download, IProgress<double> progress,
            CancellationToken skip, StartupUpdateOptions options)
        {
            Task<bool> task;
            try { task = download(progress, skip); }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Update at start: the download did not start: {ex.Message}");
                return DownloadUiResult.Failed;
            }

            var skipped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var onSkip = skip.Register(() => skipped.TrySetResult());
            var bound = Task.Delay(options.DownloadBound);
            var first = await Task.WhenAny(task, skipped.Task, bound).ConfigureAwait(false);

            if (first == task && !skip.IsCancellationRequested)
                return task.Status == TaskStatus.RanToCompletion && task.Result ? DownloadUiResult.Completed : DownloadUiResult.Failed;

            var moved = first == bound ? DownloadUiResult.Failed : DownloadUiResult.Skipped;
            if (moved == DownloadUiResult.Failed)
                Logger.Log.Warn("Update at start: the download reached its time limit; the start goes on without it.");
            await Task.WhenAny(task, Task.Delay(options.StopGrace)).ConfigureAwait(false);
            if (!task.IsCompleted) Logger.Log.Warn("Update at start: the download did not stop within the grace; the start goes on.");
            return moved;
        }
    }

    /// <summary>Probe while startup runs. Feed errors must let startup continue.</summary>
    public sealed class StartupUpdate
    {
        private sealed record Answer(bool Installed, UpdateCheckResult Result, TimeSpan TookAfterBegin);

        private readonly IAppUpdater _updater;
        private readonly UpdateAttemptStore _store;
        private readonly IStartupUpdateUi _ui;
        private readonly string _current;
        private readonly StartupUpdateOptions _options;
        private readonly bool _enabled;

        private Task<Answer> _check;
        private Stopwatch _sinceBegin;
        private UpdateAttempt _lastStart;
        private string _alreadyTried;
        private bool _repairRan, _started;
        private StartupUpdateOutcome _repairOutcome = StartupUpdateOutcome.NotRun;

        /// <summary>
        /// End-to-end mode must avoid both the update manager and network access.
        /// </summary>
        public StartupUpdate(IAppUpdater updater, UpdateAttemptStore store, IStartupUpdateUi ui, string currentVersion,
            StartupUpdateOptions options, bool enabled)
        {
            _updater = updater;
            _store = store;
            _ui = ui;
            _current = currentVersion ?? "";
            _options = options ?? StartupUpdateOptions.Default;
            _enabled = enabled;
        }

        public StartupUpdateOutcome Early { get; private set; } = StartupUpdateOutcome.NotRun;

        // Check before anything can block startup.
        // A new release may fix the failure that stops this launch.
        public void BeginCheck()
        {
            if (!_enabled)
            {
                Early = StartupUpdateOutcome.Skipped;
                Logger.Log.Info("Update at start: skipped (E2E mode).");
                return;
            }
            try
            {
                _lastStart = _store.Load();
                if (_lastStart != null && !string.Equals(_lastStart.From, _current, StringComparison.Ordinal))
                {
                    // A different running version means the previous
                    // restart no longer needs guarding.
                    Logger.Log.Info($"Update at start: {_lastStart.Target} was applied from {_lastStart.From}; now on {_current}.");
                    _store.Clear();
                    _lastStart = null;
                }
                (_check, _sinceBegin) = StartCheck();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Update at start: could not begin the check: {ex.Message}");
            }
        }

        public StartupUpdateOutcome RunEarly(string[] restartArgs)
        {
            if (Early == StartupUpdateOutcome.Skipped) return Early;
            Early = Run(_check, _sinceBegin, restartArgs, "start", honourDeferral: true);
            return Early;
        }

        /// <summary>A later failure during play must never override "Remind me later".</summary>
        internal void StartSucceeded() => _started = true;

        /// <summary>
        /// Give a failed startup one bounded retry if the first check never answered.
        /// </summary>
        public StartupUpdateOutcome RepairBeforeExit(string[] restartArgs)
        {
            if (_started) return Early;
            if (Early is not (StartupUpdateOutcome.NotRun or StartupUpdateOutcome.TimedOut or StartupUpdateOutcome.CheckFailed
                    or StartupUpdateOutcome.Deferred))
                return Early;
            if (!_enabled) return StartupUpdateOutcome.Skipped;
            if (_repairRan) return _repairOutcome;
            _repairRan = true;
            Logger.Log.Info($"Update at start: the start ends on an error and the early step ended {Early}; one more try.");
            try
            {
                Task<Answer> check;
                Stopwatch since;
                if (_check is { IsCompletedSuccessfully: true } done && Usable(done.Result))
                {
                    // Reuse a late or deferred offer to avoid another request.
                    (check, since) = (done, Stopwatch.StartNew());
                }
                else
                {
                    (check, since) = StartCheck();
                    // The original feed request can still finish first.
                    if (_check != null) check = FirstUsableAsync(_check, check);
                }
                _repairOutcome = Run(check, since, restartArgs, "failed start", honourDeferral: false);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Update at start: the repair failed: {ex.Message}");
                _repairOutcome = StartupUpdateOutcome.CheckFailed;
            }
            return _repairOutcome;
        }

        private static bool Usable(Answer a) => a is { Installed: true, Result: { CheckFailed: false } };

        private static async Task<Answer> FirstUsableAsync(Task<Answer> a, Task<Answer> b)
        {
            var first = await Task.WhenAny(a, b).ConfigureAwait(false);
            if (first.IsCompletedSuccessfully && Usable(first.Result)) return first.Result;
            return await (first == a ? b : a).ConfigureAwait(false);
        }

        private (Task<Answer>, Stopwatch) StartCheck()
        {
            var since = Stopwatch.StartNew();
            // Construct the manager off the UI thread because it reads the install folder.
            var task = Task.Run(async () =>
            {
                if (!_updater.IsInstalled) return new Answer(false, null, since.Elapsed);
                var result = await _updater.CheckAsync(CancellationToken.None).ConfigureAwait(false);
                return new Answer(true, result, since.Elapsed);
            });
            return (task, since);
        }

        private StartupUpdateOutcome Run(Task<Answer> check, Stopwatch since, string[] restartArgs, string moment, bool honourDeferral)
        {
            if (check == null) return StartupUpdateOutcome.CheckFailed;
            var waited = Stopwatch.StartNew();
            Answer answer;
            try
            {
                var remaining = _options.CheckBudget - since.Elapsed;
                // Velopack cannot cancel the check.
                // Ignore late results and allow the regular check after the window loads.
                if (!check.Wait(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero))
                {
                    Logger.Log.Warn($"Update at {moment}: no answer from the feed within {_options.CheckBudget.TotalSeconds:0} s; the start goes on.");
                    return StartupUpdateOutcome.TimedOut;
                }
                answer = check.Result;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Update at {moment}: the check failed ({(ex as AggregateException)?.InnerException?.Message ?? ex.Message}); the start goes on.");
                return StartupUpdateOutcome.CheckFailed;
            }

            string timing = $"check {answer.TookAfterBegin.TotalMilliseconds:0} ms, the start waited {waited.ElapsedMilliseconds} ms";
            if (!answer.Installed)
            {
                Logger.Log.Info($"Update at {moment}: not a Velopack install, skipped ({timing}).");
                return StartupUpdateOutcome.Skipped;
            }
            var result = answer.Result;
            if (result == null || result.CheckFailed)
            {
                Logger.Log.Warn($"Update at {moment}: the feed could not be read; the start goes on ({timing}).");
                return StartupUpdateOutcome.CheckFailed;
            }
            if (result.Status != UpdateStatus.Available || string.IsNullOrEmpty(result.Info?.Version))
            {
                Logger.Log.Info($"Update at {moment}: no newer version ({timing}).");
                return StartupUpdateOutcome.NoUpdate;
            }

            string target = result.Info.Version;
            Logger.Log.Info($"Update at {moment}: {target} is out ({timing}).");
            if (AlreadyTried(target)) return StartupUpdateOutcome.AlreadyTried;
            if (honourDeferral && IsDeferred(result))
            {
                Logger.Log.Info($"Update at {moment}: the player put {target} off on the banner; the start goes on.");
                return StartupUpdateOutcome.Deferred;
            }

            DownloadUiResult downloaded;
            try
            {
                downloaded = _ui.Download(target, (progress, skip) => DownloadBoundedAsync(result, progress, skip), _options);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Update at {moment}: the download window failed: {ex.Message}; the start goes on.");
                return StartupUpdateOutcome.DownloadFailed;
            }
            if (downloaded == DownloadUiResult.Skipped)
            {
                Logger.Log.Info($"Update at {moment}: the player skipped {target}; the start goes on.");
                Usage.UsageCounters.Default.Add(Usage.UsageItems.UpdateSkipped);
                return StartupUpdateOutcome.PlayerSkipped;
            }
            if (downloaded != DownloadUiResult.Completed)
            {
                // Skip one launch after a failed download.
                // A checksum failure blocks that package until a newer release.
                string kind = result.PackageCorrupt ? UpdateAttempt.Broken : UpdateAttempt.Download;
                _store.Save(target, _current, kind);
                Logger.Log.Warn($"Update at {moment}: {target} did not download ({kind}); nothing applied, the start goes on.");
                return StartupUpdateOutcome.DownloadFailed;
            }

            // Record the attempt first because Velopack can
            // terminate this process inside the call.
            if (!_store.Save(target, _current))
            {
                Logger.Log.Warn($"Update at {moment}: {target} is downloaded but not applied (no loop guard on disk).");
                return StartupUpdateOutcome.ApplyFailed;
            }
            try
            {
                if (_updater.VerifyAndInstall(result, restartArgs)) return StartupUpdateOutcome.Restarting;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Update at {moment}: applying {target} failed: {ex.Message}");
            }
            Logger.Log.Warn($"Update at {moment}: {target} could not be applied; the start goes on.");
            return StartupUpdateOutcome.ApplyFailed;
        }

        // Prevent automatic restart loops and immediate retries of failed downloads.
        private bool AlreadyTried(string target)
        {
            if (string.Equals(_alreadyTried, target, StringComparison.Ordinal)) return true;
            if (_lastStart == null || !string.Equals(_lastStart.Target, target, StringComparison.Ordinal)) return false;
            string reason;
            if (_lastStart.Kind == UpdateAttempt.Broken)
            {
                // Keep the checksum failure for this target only.
                reason = "its package failed its checksum at an earlier start; waiting for a newer version";
            }
            else
            {
                reason = _lastStart.Kind == UpdateAttempt.Download
                    ? "its download failed at the last start"
                    : "it was applied at the last start and this is still " + _current;
                // A one-launch delay is now spent. The next launch can retry.
                _store.Clear();
                _lastStart = null;
            }
            _alreadyTried = target;
            Logger.Log.Warn($"Update at start: {target} skipped: {reason}. The banner still offers it.");
            return true;
        }

        private bool IsDeferred(UpdateCheckResult result)
        {
            try { return _updater.IsDeferred(result); }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Update at start: the banner's deferral is unreadable: {ex.Message}");
                return false;
            }
        }

        private async Task<bool> DownloadBoundedAsync(UpdateCheckResult result, IProgress<double> progress, CancellationToken skip)
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(skip);
            bound.CancelAfter(_options.DownloadBound);
            return await _updater.DownloadAsync(result, progress, bound.Token).ConfigureAwait(false);
        }
    }
}
