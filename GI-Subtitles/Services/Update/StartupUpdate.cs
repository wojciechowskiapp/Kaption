// The update step at the very start of the app (2026-12-02, owner: "updates are always first"). A start that something
// later stops (a refused sign-in, a missing file key, a held settings file, a crash in a later step) must still receive
// the release that repairs it.

using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;

namespace GI_Subtitles.Services.Update
{
    /// <summary>What the start's update step needs from Velopack; <see cref="UpdateService"/> in the app, a fake in tests.</summary>
    public interface IAppUpdater
    {
        /// <summary>Runs from a Velopack install; read from the install folder, never the network.</summary>
        bool IsInstalled { get; }

        Task<UpdateCheckResult> CheckAsync(CancellationToken ct);

        Task<bool> DownloadAsync(UpdateCheckResult result, IProgress<double> progress, CancellationToken ct);

        /// <summary>The player chose "Remind me later" on the banner for this version less than a day ago.</summary>
        bool IsDeferred(UpdateCheckResult result);

        /// <summary>Applies and restarts; in the app Velopack ends this process inside the call.</summary>
        bool VerifyAndInstall(UpdateCheckResult result, string[] restartArgs = null);
    }

    /// <summary>The download as the window runs it: progress 0..1, and a token the player's "Skip" cancels.</summary>
    public delegate Task<bool> StartupDownload(IProgress<double> progress, CancellationToken skip);

    public enum DownloadUiResult { Completed, Failed, Skipped }

    /// <summary>Shows the download to the player and returns when it ended; the window in the app, a fake in tests.</summary>
    public interface IStartupUpdateUi
    {
        DownloadUiResult Download(string version, StartupDownload download, StartupUpdateOptions options);
    }

    public enum StartupUpdateOutcome
    {
        /// <summary>The step never ran (an exception before it); a failed start still gets the repair.</summary>
        NotRun,
        /// <summary>The E2E mode, a dev build or an unpackaged exe: nothing asked.</summary>
        Skipped,
        NoUpdate,
        /// <summary>No answer within the budget; the start went on.</summary>
        TimedOut,
        /// <summary>The feed could not be read; the start went on.</summary>
        CheckFailed,
        /// <summary>This version was applied at the last start and the app is still the old one: no second restart in a row.</summary>
        AlreadyTried,
        /// <summary>The player put this version off on the banner; a start that fails still installs it.</summary>
        Deferred,
        PlayerSkipped,
        DownloadFailed,
        ApplyFailed,
        /// <summary>Velopack is applying the update; the process ends (in the app it already has).</summary>
        Restarting,
    }

    /// <param name="CheckBudget">How long a start waits for "is there a newer version", counted from the moment the check
    /// began (it runs alongside the start's own setup).</param>
    /// <param name="SkipAfter">When the player is offered "Skip" in the download window.</param>
    /// <param name="DownloadBound">The longest the download may run before the start goes on without it.</param>
    /// <param name="StopGrace">How long a cancelled download (Skip or the bound) gets to stop before the start goes on
    /// without waiting for it.</param>
    public sealed record StartupUpdateOptions(TimeSpan CheckBudget, TimeSpan SkipAfter, TimeSpan DownloadBound, TimeSpan StopGrace)
    {
        /// <summary>
        /// 5 s: the feed answers in well under a second on a working connection, so a healthy start never waits for it;
        /// a dead network costs at most this. 8 s before Skip: a delta usually lands sooner. 10 min: a full package
        /// (~150 MB) on a slow 2 Mbit/s line, the player can skip long before. 10 s to stop: Velopack checks the token
        /// between reads, so it stops well within that.
        /// </summary>
        public static StartupUpdateOptions Default { get; } =
            new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(8), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// What the step did with <see cref="Target"/> while the app ran <see cref="From"/>: asked Velopack to apply it
    /// (<see cref="Apply"/>, the default, also for a file from before <see cref="Kind"/> existed), saw its download fail
    /// (<see cref="Download"/>), or saw its package fail its checksum (<see cref="Broken"/>).
    /// </summary>
    public sealed record UpdateAttempt(string Target, string From, long AtUnix, string Kind = null)
    {
        public const string Apply = "apply", Download = "download", Broken = "broken";
    }

    /// <summary>
    /// The loop guard's memory: one small file in the data root (not Config.json, which a held or unreadable settings file
    /// would take with it). Written just before Velopack applies an update; cleared at the first start that runs another
    /// version, or when the next start skips that version once. Never throws.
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
    /// How the window waits for the download, shared with the tests. Once the start has moved on (Skip, or the bound) the
    /// answer is final: a download that still finishes afterwards installs nothing in this start. The grace only gives
    /// the cancelled download time to let go of Velopack's update lock, and never stretches the bound.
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

            // The start moves on: decided now, whatever the download does next.
            var moved = first == bound ? DownloadUiResult.Failed : DownloadUiResult.Skipped;
            if (moved == DownloadUiResult.Failed)
                Logger.Log.Warn("Update at start: the download reached its time limit; the start goes on without it.");
            await Task.WhenAny(task, Task.Delay(options.StopGrace)).ConfigureAwait(false);
            if (!task.IsCompleted) Logger.Log.Warn("Update at start: the download did not stop within the grace; the start goes on.");
            return moved;
        }
    }

    /// <summary>
    /// The step. <see cref="BeginCheck"/> asks the feed in the background as early as logging allows;
    /// <see cref="RunEarly"/> waits for the answer (within the budget) before the first thing that can stop a start,
    /// and with a newer version downloads, applies and restarts. <see cref="RepairBeforeExit"/> gives a start that is about
    /// to end on an error one more try when the early step got no answer. Every failure is a Warn and the start goes on.
    /// </summary>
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

        /// <param name="currentVersion">This build's version as the attempt file records it.</param>
        /// <param name="enabled">False in the E2E mode: no update manager, no network.</param>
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

        /// <summary>What the early step ended with; <see cref="StartupUpdateOutcome.NotRun"/> until it ran.</summary>
        public StartupUpdateOutcome Early { get; private set; } = StartupUpdateOutcome.NotRun;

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
                    // The app runs another version than the one that asked for the update: it landed (or the player
                    // installed something else). Nothing to guard against any more.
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
        /// A gate is about to end this start: when the early step got no answer (no time, no feed, or it never ran), ask
        /// once more with the same bounds. Once a start, whatever it ends with.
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
                    // The early answer came after its budget (or the player had put it off): use it, no second request.
                    (check, since) = (done, Stopwatch.StartNew());
                }
                else
                {
                    (check, since) = StartCheck();
                    // A slow feed: the early request may still answer first (or have answered a moment ago).
                    if (_check != null) check = FirstUsableAsync(_check, check);
                }
                // A failed start overrides the player's "remind me later": this release may be the one that repairs it.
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
            // The whole probe off the UI thread, the update manager's construction included (it reads the install folder).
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
                // Velopack's check takes no token: an abandoned one finishes in the background and is ignored; the
                // regular check after the main window loads still runs.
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
                // Remembered like an apply: the next start goes on without it once. A broken package (every copy fails
                // its checksum) is skipped until a newer version is in the feed.
                string kind = result.PackageCorrupt ? UpdateAttempt.Broken : UpdateAttempt.Download;
                _store.Save(target, _current, kind);
                Logger.Log.Warn($"Update at {moment}: {target} did not download ({kind}); nothing applied, the start goes on.");
                return StartupUpdateOutcome.DownloadFailed;
            }

            // On disk before the call: Velopack ends this process inside it. Without it nothing would stop a second
            // automatic restart into the same version, so no unattended restart then.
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

        /// <summary>
        /// The loop guard: no second automatic restart into the same version in a row, no download of the same version
        /// right after it failed, and none at all of a package that failed its checksum until a newer version is out.
        /// </summary>
        private bool AlreadyTried(string target)
        {
            if (string.Equals(_alreadyTried, target, StringComparison.Ordinal)) return true;
            if (_lastStart == null || !string.Equals(_lastStart.Target, target, StringComparison.Ordinal)) return false;
            string reason;
            if (_lastStart.Kind == UpdateAttempt.Broken)
            {
                // Kept: the same broken package would fail again; a newer target is tried at once.
                reason = "its package failed its checksum at an earlier start; waiting for a newer version";
            }
            else
            {
                reason = _lastStart.Kind == UpdateAttempt.Download
                    ? "its download failed at the last start"
                    : "it was applied at the last start and this is still " + _current;
                // Spent: the start after this one tries again.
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
