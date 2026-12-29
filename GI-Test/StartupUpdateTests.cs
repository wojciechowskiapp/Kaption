using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Update;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    /// <summary>
    /// The update step at the very start (2026-12-02): a start that something later stops (a refused sign-in, a missing
    /// file key, a held settings file) must still receive the release that repairs it. Nothing here calls the network:
    /// the updater is a fake, and the attempt file lives in a folder of the test's own.
    /// </summary>
    [TestClass]
    public class StartupUpdateTests
    {
        private const string Current = "2.6.2.0";
        private static readonly StartupUpdateOptions Fast = new(
            CheckBudget: TimeSpan.FromSeconds(10), SkipAfter: TimeSpan.Zero, DownloadBound: TimeSpan.FromSeconds(5),
            StopGrace: TimeSpan.FromMilliseconds(300));

        /// <summary>For a check that never answers; a healthy one gets the long budget, or a busy PC fails it.</summary>
        private static readonly StartupUpdateOptions ShortCheck = Fast with { CheckBudget = TimeSpan.FromMilliseconds(200) };

        private string _dir;
        private UpdateAttemptStore _store;

        [TestInitialize]
        public void Init()
        {
            _dir = Path.Combine(Path.GetTempPath(), "kaption-tests", "startup-update-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _store = new UpdateAttemptStore(Path.Combine(_dir, "update-at-start.json"));
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        private StartupUpdate Make(FakeUpdater updater, FakeUi ui, bool enabled = true, StartupUpdateOptions options = null) =>
            new(updater, _store, ui, Current, options ?? Fast, enabled);

        [TestMethod]
        public void NotInstalled_NoCall_NoWindow_StartGoesOn()
        {
            var updater = new FakeUpdater { Installed = false };
            var ui = new FakeUi();
            var step = Make(updater, ui);

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.Skipped, step.RunEarly(null));

            Assert.AreEqual(0, updater.Checks, "a dev build or an unpackaged exe asks the feed nothing");
            Assert.AreEqual(0, ui.Shown);
            Assert.AreEqual(StartupUpdateOutcome.Skipped, step.RepairBeforeExit(null), "nothing to repair from either");
            Assert.AreEqual(0, updater.Checks);
        }

        [TestMethod]
        public void E2EMode_DoesNotEvenAskVelopack()
        {
            var updater = new FakeUpdater();
            var step = Make(updater, new FakeUi(), enabled: false);

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.Skipped, step.RunEarly(null));

            Assert.AreEqual(0, updater.InstalledReads, "the end-to-end mode never constructs the update manager");
            Assert.AreEqual(0, updater.Checks);
        }

        [TestMethod]
        public void NoUpdate_NoWindow_AndNoRepairAtTheExit()
        {
            var updater = new FakeUpdater();
            var ui = new FakeUi();
            var step = Make(updater, ui);

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.NoUpdate, step.RunEarly(null));
            Assert.AreEqual(StartupUpdateOutcome.NoUpdate, step.RepairBeforeExit(null), "the early step had its answer");

            Assert.AreEqual(1, updater.Checks);
            Assert.AreEqual(0, ui.Shown, "a healthy start without an update shows nothing");
        }

        [TestMethod]
        public void UpdateFound_DownloadsAppliesAndRestarts_InThatOrder_KeepingTheTrayArgument()
        {
            var updater = new FakeUpdater { Offer = "2.6.3" };
            var ui = new FakeUi();
            var step = Make(updater, ui);

            step.BeginCheck();
            var outcome = step.RunEarly(new[] { "--tray" });

            Assert.AreEqual(StartupUpdateOutcome.Restarting, outcome);
            CollectionAssert.AreEqual(new[] { "check", "download", "apply" }, updater.Calls);
            Assert.AreEqual(1, ui.Shown, "the player sees what is happening");
            CollectionAssert.AreEqual(new[] { "--tray" }, updater.RestartArgs, "a start with Windows comes back in the tray");
            var attempt = _store.Load();
            Assert.IsNotNull(attempt, "the attempt is on disk before Velopack ends the process");
            Assert.AreEqual("2.6.3", attempt.Target);
            Assert.AreEqual(Current, attempt.From);
        }

        [TestMethod]
        public void CheckTimesOut_TheStartGoesOn_ThenTheExitRepairTriesOnceMore()
        {
            var updater = new FakeUpdater { HangCheck = true };
            var ui = new FakeUi();
            var step = Make(updater, ui, options: ShortCheck);

            step.BeginCheck();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.AreEqual(StartupUpdateOutcome.TimedOut, step.RunEarly(null));
            Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(3), $"held {watch.Elapsed} past a 200 ms budget");
            Assert.AreEqual(0, ui.Shown);

            updater.HangCheck = false;
            updater.Offer = "2.6.3";
            Assert.AreEqual(StartupUpdateOutcome.Restarting, step.RepairBeforeExit(null), "a gate failed: one more try");
            Assert.AreEqual(2, updater.Checks);
            Assert.AreEqual(StartupUpdateOutcome.Restarting, step.RepairBeforeExit(null));
            Assert.AreEqual(2, updater.Checks, "the repair runs once a start");
        }

        [TestMethod]
        public void CheckFails_TheStartGoesOn_AndTheExitRepairRuns()
        {
            var updater = new FakeUpdater { FailCheck = true };
            var step = Make(updater, new FakeUi());

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.CheckFailed, step.RunEarly(null));
            updater.FailCheck = false;
            Assert.AreEqual(StartupUpdateOutcome.NoUpdate, step.RepairBeforeExit(null));
            Assert.AreEqual(2, updater.Checks);
        }

        [TestMethod]
        public void CheckThrows_TheStartGoesOn()
        {
            var updater = new FakeUpdater { ThrowOnCheck = true };
            var step = Make(updater, new FakeUi());

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.CheckFailed, step.RunEarly(null));
        }

        [TestMethod]
        public void DownloadFails_NothingIsApplied_TheStartGoesOn()
        {
            var updater = new FakeUpdater { Offer = "2.6.3", DownloadSucceeds = false };
            var step = Make(updater, new FakeUi());

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.DownloadFailed, step.RunEarly(null));
            CollectionAssert.AreEqual(new[] { "check", "download" }, updater.Calls, "no apply without a whole download");
        }

        [TestMethod]
        public void DownloadThrows_NothingIsApplied_TheStartGoesOn()
        {
            var updater = new FakeUpdater { Offer = "2.6.3", ThrowOnDownload = true };
            var step = Make(updater, new FakeUi());

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.DownloadFailed, step.RunEarly(null));
            CollectionAssert.DoesNotContain(updater.Calls, "apply");
        }

        [TestMethod]
        public void DownloadPastItsBound_IsCancelled_NothingIsApplied()
        {
            var updater = new FakeUpdater { Offer = "2.6.3", HangDownload = true };
            var options = Fast with { DownloadBound = TimeSpan.FromMilliseconds(150) };
            var step = Make(updater, new FakeUi(), options: options);

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.DownloadFailed, step.RunEarly(null));
            Assert.IsTrue(updater.DownloadCancelled, "the download is cancelled, so Velopack's update lock is let go");
            CollectionAssert.DoesNotContain(updater.Calls, "apply");
        }

        [TestMethod]
        public void PlayerSkips_NothingIsApplied_AndTheExitDoesNotAskAgain()
        {
            var updater = new FakeUpdater { Offer = "2.6.3", HangDownload = true };
            var ui = new FakeUi { PressSkip = true };
            var step = Make(updater, ui);

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.PlayerSkipped, step.RunEarly(null));
            Assert.IsTrue(updater.DownloadCancelled);
            CollectionAssert.DoesNotContain(updater.Calls, "apply");
            Assert.AreEqual(StartupUpdateOutcome.PlayerSkipped, step.RepairBeforeExit(null));
            Assert.AreEqual(1, updater.Checks);
        }

        [TestMethod]
        public void ApplyFails_TheStartGoesOn()
        {
            var updater = new FakeUpdater { Offer = "2.6.3", ApplySucceeds = false };
            var step = Make(updater, new FakeUi());

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.ApplyFailed, step.RunEarly(null));
        }

        [TestMethod]
        public void SameVersionTriedAtTheLastStart_IsSkipped_ThenTriedAgainAtTheNext()
        {
            _store.Save("2.6.3", Current);
            var updater = new FakeUpdater { Offer = "2.6.3" };
            var ui = new FakeUi();
            var step = Make(updater, ui);

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.AlreadyTried, step.RunEarly(null));
            Assert.AreEqual(0, ui.Shown, "no second automatic restart in a row");
            Assert.AreEqual(StartupUpdateOutcome.AlreadyTried, step.RepairBeforeExit(null), "nor through the exit repair");
            Assert.AreEqual(0, ui.Shown);
            Assert.IsNull(_store.Load(), "the record is spent: the start after this one tries again");

            var next = Make(new FakeUpdater { Offer = "2.6.3" }, ui);
            next.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.Restarting, next.RunEarly(null));
        }

        [TestMethod]
        public void ANewerVersionThanTheOneTried_IsTried()
        {
            _store.Save("2.6.3", Current);
            var step = Make(new FakeUpdater { Offer = "2.6.4" }, new FakeUi());

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.Restarting, step.RunEarly(null));
        }

        [TestMethod]
        public void AnAttemptFromAnOlderVersion_IsCleared_TheUpdateLanded()
        {
            _store.Save("2.6.2", "2.6.1.0");
            var step = Make(new FakeUpdater(), new FakeUi());

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.NoUpdate, step.RunEarly(null));
            Assert.IsNull(_store.Load());
        }

        // ── Second review round ──

        [TestMethod]
        public void VelopackNeverInstallsAStagedPackageOnItsOwn_TheStepDecides()
        {
            // A package left staged (a download that finished after Skip, a failed apply) is installed only through the
            // step's loop guard and the banner's deferral, or by the banner; Velopack's launch auto-apply is off.
            string main = Method(App(), "Main");
            StringAssert.Contains(main, ".SetAutoApplyOnStartup(false)");
        }

        [TestMethod]
        public void ADownloadFinishingAfterItsBound_IsNotApplied_EvenWithinTheGrace()
        {
            // The start went on at the bound: a download that ignores its token and finishes in the grace installs nothing.
            var updater = new FakeUpdater { Offer = "2.6.3", FinishAfter = TimeSpan.FromMilliseconds(250) };
            var options = Fast with { DownloadBound = TimeSpan.FromMilliseconds(100), StopGrace = TimeSpan.FromSeconds(1) };
            var step = Make(updater, new FakeUi(), options: options);

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.DownloadFailed, step.RunEarly(null));
            CollectionAssert.DoesNotContain(updater.Calls, "apply");
        }

        [TestMethod]
        public void AFailedDownload_IsSkippedOnceAtTheNextStart_ThenTriedAgain()
        {
            var first = Make(new FakeUpdater { Offer = "2.6.3", DownloadSucceeds = false }, new FakeUi());
            first.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.DownloadFailed, first.RunEarly(null));

            var second = new FakeUpdater { Offer = "2.6.3" };
            var next = Make(second, new FakeUi());
            next.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.AlreadyTried, next.RunEarly(null));
            CollectionAssert.DoesNotContain(second.Calls, "download");

            var third = Make(new FakeUpdater { Offer = "2.6.3" }, new FakeUi());
            third.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.Restarting, third.RunEarly(null));
        }

        [TestMethod]
        public void ABrokenPublishedPackage_IsSkippedUntilANewerVersionIsOut()
        {
            var first = Make(new FakeUpdater { Offer = "2.6.3", CorruptPackage = true }, new FakeUi());
            first.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.DownloadFailed, first.RunEarly(null));

            for (int start = 0; start < 3; start++)
            {
                var again = new FakeUpdater { Offer = "2.6.3" };
                var step = Make(again, new FakeUi());
                step.BeginCheck();
                Assert.AreEqual(StartupUpdateOutcome.AlreadyTried, step.RunEarly(null), $"start {start}");
                CollectionAssert.DoesNotContain(again.Calls, "download");
            }

            var newer = Make(new FakeUpdater { Offer = "2.6.4" }, new FakeUi());
            newer.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.Restarting, newer.RunEarly(null), "a newer version is tried at once");
        }

        [TestMethod]
        public void TheWindowFailingToOpen_IsNotAFailedStart()
        {
            var updater = new FakeUpdater { Offer = "2.6.3" };
            var step = Make(updater, new FakeUi { Throw = true });

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.DownloadFailed, step.RunEarly(null));
            CollectionAssert.DoesNotContain(updater.Calls, "apply");
        }

        [TestMethod]
        public void AttemptStore_SurvivesAnUnreadableFile()
        {
            File.WriteAllText(Path.Combine(_dir, "update-at-start.json"), "{ not json");
            Assert.IsNull(_store.Load());
            _store.Save("2.6.3", Current);
            Assert.AreEqual("2.6.3", _store.Load().Target);
            _store.Clear();
            Assert.IsNull(_store.Load());
        }

        // ── First review round ──

        [TestMethod]
        public void ALateEarlyAnswer_IsUsedByTheExitRepair_WithoutASecondRequest()
        {
            var late = new TaskCompletionSource<UpdateCheckResult>();
            var updater = new FakeUpdater { OnCheck = n => n == 1 ? late.Task : null };
            var step = Make(updater, new FakeUi());

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.TimedOut, step.RunEarly(null));
            late.SetResult(UpdateCheckResult.ForTest("2.6.3")); // the feed answers while the sign-in is open
            Thread.Sleep(50);

            Assert.AreEqual(StartupUpdateOutcome.Restarting, step.RepairBeforeExit(null));
            Assert.AreEqual(1, updater.Checks, "the answer already found is used");
        }

        [TestMethod]
        public void AnEarlyRequestStillOpen_CanStillAnswerTheExitRepair()
        {
            var late = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var updater = new FakeUpdater
            {
                // The first request answers once the repair has sent its own, which never answers.
                OnCheck = n =>
                {
                    if (n == 1) return late.Task;
                    late.TrySetResult(UpdateCheckResult.ForTest("2.6.3"));
                    return new TaskCompletionSource<UpdateCheckResult>().Task;
                },
            };
            var step = Make(updater, new FakeUi(), options: Fast with { CheckBudget = TimeSpan.FromMilliseconds(400) });

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.TimedOut, step.RunEarly(null));

            Assert.AreEqual(StartupUpdateOutcome.Restarting, step.RepairBeforeExit(null));
            Assert.AreEqual(2, updater.Checks);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void AVersionThePlayerPutOff_OnlyRepairsAFailedStart(bool started)
        {
            var updater = new FakeUpdater { Offer = "2.6.3", Deferred = true };
            var ui = new FakeUi();
            var step = Make(updater, ui);

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.Deferred, step.RunEarly(null));
            Assert.AreEqual(0, ui.Shown, "\"Remind me later\" on the banner holds at an ordinary start");

            if (started)
            {
                step.StartSucceeded();
                Assert.AreEqual(StartupUpdateOutcome.Deferred, step.RepairBeforeExit(null), "a Windows block during play");
                CollectionAssert.AreEqual(new[] { "check" }, updater.Calls, "no download or restart after a successful launch");
                Assert.AreEqual(0, ui.Shown);
                return;
            }
            Assert.AreEqual(StartupUpdateOutcome.Restarting, step.RepairBeforeExit(null), "a start that fails gets the release anyway");
            Assert.AreEqual(1, updater.Checks, "with the answer it already had");
        }

        [TestMethod]
        public void ADownloadThatIgnoresItsToken_StillEndsTheWait_AtTheBoundAndTheGrace()
        {
            var never = new TaskCompletionSource<bool>();
            var options = Fast with { DownloadBound = TimeSpan.FromMilliseconds(150), StopGrace = TimeSpan.FromMilliseconds(150) };
            var watch = System.Diagnostics.Stopwatch.StartNew();

            var result = StartupUpdateWindowLogic.RunAsync((_, _) => never.Task, null, CancellationToken.None, options)
                .WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();

            Assert.AreEqual(DownloadUiResult.Failed, result);
            Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(3), $"waited {watch.Elapsed}");
        }

        [TestMethod]
        public void ADownloadThatFinishesAfterSkip_IsNotApplied()
        {
            var updater = new FakeUpdater { Offer = "2.6.3", IgnoreCancel = true };
            var step = Make(updater, new FakeUi { PressSkip = true });

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.PlayerSkipped, step.RunEarly(null));
            CollectionAssert.DoesNotContain(updater.Calls, "apply", "Skip is final");
        }

        [TestMethod]
        public void NoLoopGuardOnDisk_NoUnattendedRestart()
        {
            var unwritable = new UpdateAttemptStore(_dir); // a folder, so the file cannot be written
            var updater = new FakeUpdater { Offer = "2.6.3" };
            var step = new StartupUpdate(updater, unwritable, new FakeUi(), Current, Fast, enabled: true);

            step.BeginCheck();
            Assert.AreEqual(StartupUpdateOutcome.ApplyFailed, step.RunEarly(null));
            CollectionAssert.DoesNotContain(updater.Calls, "apply");
        }

        // ── The start itself (App.OnStartup reads in order; its gates live in App.xaml.cs) ──

        [TestMethod]
        public void OnStartup_TheUpdateStepComesBeforeEveryGateThatCanStopAStart()
        {
            string body = OnStartupBody();
            int begin = body.IndexOf("BeginCheck()", StringComparison.Ordinal);
            int early = body.IndexOf("RunStartupUpdateEarly()", StringComparison.Ordinal);
            Assert.IsTrue(begin >= 0 && early > begin, "the check starts, then the start waits for its answer");

            foreach (string gate in new[]
                     {
                         "AppControlBlock.FindBlockedReference", "CloseBecauseSettingsAreHeld()", "RunFirstRunSetup()",
                         // The crash-report question moved to the main window (PrivacyQuestionWindow): no gate before it.
                         "EnsureEulaAccepted()", "EnsureActivated()",
                         "EnsureFileProtectionSecret()", "new Views.MainWindow()",
                     })
            {
                int at = body.IndexOf(gate, StringComparison.Ordinal);
                Assert.IsTrue(at >= 0, $"{gate} is still part of the start");
                Assert.IsTrue(early < at, $"the update step must run before {gate}");
            }
        }

        [TestMethod]
        public void OnStartup_EveryFailedStartEndsThroughTheRepair()
        {
            string body = OnStartupBody();
            var bare = Regex.Matches(body, @"(?<![\w.])Shutdown\(\s*(?!0\s*\))[^)\s]").Cast<Match>().Select(m => m.Value).ToList();
            Assert.AreEqual(0, bare.Count,
                "a gate that ends the start calls EndFailedStart (the update repair, then Shutdown): " + string.Join(", ", bare));
            StringAssert.Contains(App(), "private void QuitBecauseWindowsBlockedAFile");
            StringAssert.Contains(Method(App(), "QuitBecauseWindowsBlockedAFile"), "EndFailedStart(4)",
                "the App Control quit ends through the repair too");
        }

        private static string App() =>
            File.ReadAllText(Path.Combine(RepoRoot(), "GI-Subtitles", "App.xaml.cs")).Replace("\r\n", "\n");

        private static string OnStartupBody() => Method(App(), "RunStart");   // OnStartup itself only catches

        /// <summary>The text of a method of App: from its signature to the next member at the same indent.</summary>
        private static string Method(string source, string name)
        {
            var sig = Regex.Match(source, @"\n        [^\n]*\b" + name + @"\([^\n]*\)\s*\n        \{");
            Assert.IsTrue(sig.Success, $"App.{name} not found");
            int end = source.IndexOf("\n        }\n", sig.Index, StringComparison.Ordinal);
            return source.Substring(sig.Index, end - sig.Index);
        }

        // ── Fakes ──

        private sealed class FakeUpdater : IAppUpdater
        {
            public bool Installed = true;
            public string Offer;
            public volatile bool HangCheck;
            public bool FailCheck, ThrowOnCheck, ThrowOnDownload, HangDownload, IgnoreCancel, Deferred, CorruptPackage;
            /// <summary>Ignores its token and finishes whole after this long.</summary>
            public TimeSpan? FinishAfter;
            public bool DownloadSucceeds = true, ApplySucceeds = true;
            /// <summary>Per call (1, 2, ...): a check that answers when the test says so; null = the fields above.</summary>
            public Func<int, Task<UpdateCheckResult>> OnCheck;
            public int Checks, InstalledReads;
            public volatile bool DownloadCancelled;
            public string[] RestartArgs;
            public readonly List<string> Calls = new();

            public bool IsInstalled { get { InstalledReads++; return Installed; } }

            public bool IsDeferred(UpdateCheckResult result) => Deferred;

            public async Task<UpdateCheckResult> CheckAsync(CancellationToken ct)
            {
                int n = Interlocked.Increment(ref Checks);
                lock (Calls) Calls.Add("check");
                if (OnCheck?.Invoke(n) is { } scripted) return await scripted;
                if (HangCheck) await Task.Delay(Timeout.Infinite, CancellationToken.None);
                if (ThrowOnCheck) throw new InvalidOperationException("feed parse");
                if (FailCheck) return UpdateCheckResult.Failed(new Version(2, 6, 2, 0));
                return Offer == null
                    ? UpdateCheckResult.None(new Version(2, 6, 2, 0))
                    : UpdateCheckResult.ForTest(Offer);
            }

            public async Task<bool> DownloadAsync(UpdateCheckResult result, IProgress<double> progress, CancellationToken ct)
            {
                lock (Calls) Calls.Add("download");
                if (ThrowOnDownload) throw new IOException("disk full");
                if (HangDownload)
                {
                    try { await Task.Delay(Timeout.Infinite, ct); }
                    catch (OperationCanceledException) { DownloadCancelled = true; throw; }
                }
                if (FinishAfter is { } after)
                {
                    await Task.Delay(after, CancellationToken.None);
                    return true;
                }
                if (CorruptPackage)
                {
                    result.PackageCorrupt = true;
                    return false;
                }
                if (IgnoreCancel)
                {
                    // Finishes whole after the Skip, as a download in its last step would.
                    while (!ct.IsCancellationRequested) await Task.Delay(10);
                    DownloadCancelled = true;
                    await Task.Delay(50);
                    return true;
                }
                progress?.Report(1.0);
                return DownloadSucceeds;
            }

            public bool VerifyAndInstall(UpdateCheckResult result, string[] restartArgs = null)
            {
                lock (Calls) Calls.Add("apply");
                RestartArgs = restartArgs;
                return ApplySucceeds;
            }
        }

        /// <summary>The window without a window: the real window's wait, Skip pressed after 20 ms if asked.</summary>
        private sealed class FakeUi : IStartupUpdateUi
        {
            public bool PressSkip, Throw;
            public int Shown;

            public DownloadUiResult Download(string version, StartupDownload download, StartupUpdateOptions options)
            {
                Shown++;
                if (Throw) throw new InvalidOperationException("XAML");
                using var skip = new CancellationTokenSource();
                if (PressSkip) skip.CancelAfter(20);
                return StartupUpdateWindowLogic.RunAsync(download, new Progress<double>(), skip.Token, options)
                    .GetAwaiter().GetResult();
            }
        }
    }
}
