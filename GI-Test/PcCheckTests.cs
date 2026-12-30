// Sustained slow reads justify a warning. A fast session overrides an estimate based on hardware alone.

using System;
using System.Collections.Generic;
using GI_Subtitles.Services.Diagnostics;
using GI_Subtitles.Services.Observability;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class PcCheckTests
    {
        private sealed class Reports : IPcReports
        {
            public readonly List<string> Sent = new();
            public bool Allowed = true;
            public bool CannotKeepUp(PcReason reason) { if (Allowed) Sent.Add("cannot:" + reason); return Allowed; }
            public void RecoveryExhausted() => Sent.Add("exhausted");
        }

        private DateTimeOffset _now = new(2026, 12, 21, 18, 0, 0, TimeSpan.Zero);
        private ulong _free = 6UL << 30;
        private MemorySettingsStore _store;
        private Reports _reports;

        private static readonly PcSnapshot BigPc = new(32UL << 30, 20UL << 30, 16, "Ryzen 7", X86Level.V3,
            new[] { new GpuFact("RTX 4070", 12288, false) }, "10.0.26100.0");
        private static readonly PcSnapshot SmallPc = new(8_350_000_000UL, 900_000_000UL, 4, "Core i3", X86Level.V3,
            new[] { new GpuFact("Intel UHD 620", 128, false) }, "10.0.19045.0");

        private PcCheck NewCheck()
        {
            _store = new MemorySettingsStore();
            _reports = new Reports();
            var check = new PcCheck(_store, () => _now, () => _free, _reports);
            check.ReaderReady(new ReaderFacts("CPUExecutionProvider", "PP-OCRv6 mobile", false, 900));
            check.SessionStarted();
            return check;
        }

        private bool Play(PcCheck check, int reads, double ms, bool line = true)
        {
            bool told = false;
            for (int i = 0; i < reads; i++)
            {
                if (check.RecordRead(ms, line))
                {
                    told = true;
                    check.BalloonShown(PcReason.ReadingSlow);
                }
                _now = _now.AddSeconds(2);
            }
            return told;
        }

        private static readonly PcReaderState Cpu = new(OnGpu: false, UsableGpu: true, GpuSwitchedOff: false, GpuQuarantined: false);

        [TestMethod]
        public void ASlowPc_GetsTheStartLineAndOneTrayNotice()
        {
            var check = NewCheck();
            Assert.IsFalse(Play(check, 3 + 60, 1700), "not before the slowness lasted two full windows");
            bool told = Play(check, 20, 1700);

            Assert.IsTrue(told, "reads of 1.7 s: the tray tells the player");
            Assert.AreEqual(new PcVerdict(PcVerdictKind.CannotKeepUp, PcReason.ReadingSlow), check.StartVerdict(BigPc));
            Assert.AreEqual("PcCheck_Line_SlowOnCpu", PcAdvice.LineFor(check.StartVerdict(BigPc).Value.Reason, Cpu).Key);
            CollectionAssert.AreEqual(new[] { "cannot:ReadingSlow" }, _reports.Sent, "one report");

            Assert.IsFalse(Play(check, 200, 1700), "one tray notice per run");
            check.EndSession("stopped");
            check.SessionStarted();
            Assert.IsFalse(Play(check, 120, 1700), "and not again in the next session of the same run");
            Assert.AreEqual(1, _reports.Sent.Count, "one report a day");
        }

        [TestMethod]
        public void AFastPc_AndALoadingBurst_SayNothing()
        {
            var check = NewCheck();
            Assert.IsFalse(Play(check, 3 + 60, 45), "fast reads");
            Assert.IsNull(check.StartVerdict(BigPc));

            // The game loads: a dozen reads of 3 s among fast ones.
            Assert.IsFalse(Play(check, 12, 3000));
            Assert.IsFalse(Play(check, 40, 50));
            check.EndSession("stopped");
            Assert.IsNull(check.StartVerdict(BigPc), "a loading burst gives no line");
            Assert.AreEqual(0, _reports.Sent.Count);
        }

        [TestMethod]
        public void ALoadingBurstAtTheStart_SaysNothing_AndAnHourOfFastReadsKeepsStartQuiet()
        {
            // Auto-start begins reading as the game comes to the front, often on a loading screen.
            var check = NewCheck();
            Assert.IsFalse(Play(check, 3 + 23, 1600), "a loading burst alone does not tell the tray");
            Assert.IsFalse(Play(check, 1800, 45));
            check.EndSession("stopped");
            Assert.IsNull(check.StartVerdict(BigPc), "a mostly fast session gives no line");
            Assert.AreEqual(0, _reports.Sent.Count);
        }

        [TestMethod]
        public void ToldNearTheEndOfALongFastSession_StartKeepsTheAdvice()
        {
            var check = NewCheck();
            Play(check, 3 + 1800, 45);
            Assert.IsTrue(Play(check, 110, 1700), "memory filled up late: the tray tells the player");
            Play(check, 25, 45); // the game closes and a few quick reads follow
            check.EndSession("stopped");
            Assert.AreEqual(new PcVerdict(PcVerdictKind.CannotKeepUp, PcReason.ReadingSlow), check.StartVerdict(BigPc));
        }

        [TestMethod]
        public void ALongSlowStart_ThenFastPlay_IsFine()
        {
            var check = NewCheck();
            Assert.IsTrue(Play(check, 3 + 90, 3000), "slow for long enough to be told");
            Play(check, 400, 45);
            check.EndSession("stopped");
            Assert.IsNull(check.StartVerdict(BigPc), "the PC kept up for the rest of the session");
        }

        [TestMethod]
        public void ASessionThatWasOnlyALoadingBurst_LeavesStartAsItWas()
        {
            var check = NewCheck();
            Play(check, 3 + 23, 1600);
            check.EndSession("stopped");
            Assert.IsNull(check.StartVerdict(BigPc), "too short to say the PC is slow");
        }

        [TestMethod]
        public void StartingSubtitlesAgain_JudgesOnlyTheNewReads()
        {
            var check = NewCheck();
            Play(check, 3 + 80, 1700);
            check.EndSession("stopped");
            Assert.IsNotNull(check.StartVerdict(BigPc));

            check.SessionStarted();
            Play(check, 30, 45);
            check.EndSession("stopped");
            Assert.IsNull(check.StartVerdict(BigPc), "the old slow reads are not judged again");
        }

        [TestMethod]
        public void RecoveryExhaustedAgainInALaterSession_KeepsTheStartLine()
        {
            var check = NewCheck();
            check.RecoveryExhausted();
            check.EndSession("stopped");
            check.SessionStarted();
            Play(check, 30, 45);
            Assert.IsFalse(check.RecoveryExhausted(), "the tray and the report once a run");
            check.EndSession("stopped");
            Assert.AreEqual(PcReason.RecoveryExhausted, check.StartVerdict(BigPc)?.Reason, "Start still says it");
            CollectionAssert.AreEqual(new[] { "exhausted" }, _reports.Sent);
        }

        [TestMethod]
        public void ALongSessionKeepsTheFirstMedianOnlyUntilTheReaderOrSessionChanges()
        {
            var timings = new ReadTimings();
            for (int i = 0; i < PcVerdicts.WindowReads; i++) timings.Record(90, true);
            timings.StartPeriod();
            for (int i = 0; i < ReadTimings.Capacity; i++) timings.Record(1600, true);
            Assert.AreEqual((90d, 1600d), timings.WindowMedians());
            timings.ReaderBuilt(1);
            timings.Record(3000, false);
            timings.Record(50, true);
            Assert.AreEqual((0d, 50d), timings.WindowMedians());
            for (int i = 1; i < PcVerdicts.WindowReads; i++) timings.RecordTimeout(15000);
            Assert.AreEqual((15000d, 15000d), timings.WindowMedians());
            timings.StartWindow();
            Assert.AreEqual((0d, 0d), timings.WindowMedians());
        }

        [TestMethod]
        public void AShortSession_IsNotJudged()
        {
            var check = NewCheck();
            Assert.IsFalse(Play(check, 3 + PcVerdicts.MinReads - 1, 5000), "too few reads to judge");
            check.EndSession("stopped");
            Assert.IsNull(check.Stored);
        }

        [TestMethod]
        public void SlowReadsWithLittleFreeMemory_NameMemory()
        {
            var check = NewCheck();
            _free = 500UL << 20;
            Play(check, 3 + 80, 1000);
            check.EndSession("stopped");
            Assert.AreEqual(new PcVerdict(PcVerdictKind.MayLag, PcReason.MemoryShort), check.StartVerdict(BigPc));
        }

        [TestMethod]
        [DataRow(6144, PcReason.Timeouts)]
        [DataRow(500, PcReason.MemoryShort)]
        public void TimeoutsCount_EvenWhenTheFinishedReadsAreFast(int freeMiB, PcReason expected)
        {
            var check = NewCheck();
            _free = (ulong)freeMiB << 20;
            if (expected == PcReason.MemoryShort) check.Dismiss(PcReason.Timeouts);
            Play(check, 3, 50);
            for (int i = 0; i < 2 * PcVerdicts.SustainedReads; i++)
            {
                if (i % 3 == 0) check.RecordTimeout(15000); else check.RecordRead(60, true);
            }
            Assert.AreEqual(PcVerdictKind.CannotKeepUp, check.Stored?.Kind);
            Assert.AreEqual(expected, check.Stored?.Reason);
            check.EndSession("stopped");
            var reopened = new PcCheck(_store, () => _now, () => _free, _reports);
            Assert.AreEqual(expected, reopened.StartVerdict(BigPc)?.Reason);
        }

        [TestMethod]
        public void ASmallPc_GetsAHint_UntilItReadsFast()
        {
            var check = NewCheck();
            Assert.AreEqual(new PcVerdict(PcVerdictKind.MayLag, PcReason.SmallMemory), check.StartVerdict(SmallPc),
                "nominal 8 GB (7.8 GB) gets the mild hint before any session");
            Assert.IsNull(check.StartVerdict(BigPc));

            Play(check, 3 + 40, 120);
            check.EndSession("stopped");
            Assert.IsNull(check.StartVerdict(SmallPc), "it read fast: the hint is gone");
        }

        [TestMethod]
        public void AClosedLine_StaysClosed_UntilTheReasonChanges()
        {
            var check = NewCheck();
            Play(check, 3 + 80, 1000);
            check.EndSession("stopped");
            Assert.AreEqual(PcReason.ReadingSlow, check.StartVerdict(BigPc)?.Reason);

            check.Dismiss(PcReason.ReadingSlow);
            Assert.IsNull(check.StartVerdict(BigPc));

            check.SessionStarted();
            _free = 300UL << 20;
            Play(check, 80, 1000);
            check.EndSession("stopped");
            Assert.AreEqual(PcReason.MemoryShort, check.StartVerdict(BigPc)?.Reason, "a new reason shows again");
        }

        [TestMethod]
        public void RecoveryExhausted_ReachesThePlayer_AndReportsOnce()
        {
            var check = NewCheck();
            Assert.IsTrue(check.RecoveryExhausted(), "the tray tells the player");
            Assert.IsFalse(check.RecoveryExhausted(), "once per run");
            CollectionAssert.AreEqual(new[] { "exhausted" }, _reports.Sent, "exactly one report");
            Assert.AreEqual(new PcVerdict(PcVerdictKind.CannotKeepUp, PcReason.RecoveryExhausted), check.StartVerdict(BigPc), "Start says it too");
            Assert.AreEqual("PcCheck_Line_CannotKeepUp", PcAdvice.LineFor(PcReason.RecoveryExhausted, Cpu).Key);
        }

        [TestMethod]
        public void TheTrayNotice_ComesAtMostOnceAWeek()
        {
            var check = NewCheck();
            Assert.IsTrue(Play(check, 3 + 80, 2000));
            var nextRun = new PcCheck(_store, () => _now, () => _free, _reports);
            nextRun.ReaderReady(new ReaderFacts("CPUExecutionProvider", "m", false, 1));
            nextRun.SessionStarted();
            Assert.IsFalse(Play(nextRun, 3 + 80, 2000), "a later run the same week: no notice");
            _now = _now.AddDays(7);
            var weekLater = new PcCheck(_store, () => _now, () => _free, _reports);
            weekLater.ReaderReady(new ReaderFacts("CPUExecutionProvider", "m", false, 1));
            weekLater.SessionStarted();
            Assert.IsTrue(Play(weekLater, 3 + 80, 2000), "a week later it may tell again");
        }

        [TestMethod]
        public void RecordingAReadAllocatesNothing()
        {
            var check = NewCheck();
            Play(check, 3 + 50, 40);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < PcCheck.EvaluateEvery - 1; i++) check.RecordRead(40, true);
            Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before, "bytes allocated between two judgements");
        }

        [TestMethod]
        public void OldConsent_SendsErrorsOnly_UntilTheNewTextIsAnswered()
        {
            var store = new MemorySettingsStore().With(CrashConsent.EnabledKey, true).With(CrashConsent.PromptShownKey, true);
            var consent = new CrashConsent(store);
            Assert.AreEqual(CrashReportLevel.ErrorsOnly, consent.Level, "a yes to the old text: no PC facts");
            Assert.IsTrue(consent.QuestionOwed, "the new question is owed");

            consent.QuestionClosed();
            Assert.AreEqual(CrashReportLevel.ErrorsOnly, consent.Level, "closing without an answer keeps the old answer");
            Assert.IsFalse(consent.QuestionOwed, "asked once");

            consent.Answer(true, "test");
            Assert.AreEqual(CrashReportLevel.WithRunReports, consent.Level);
            consent.Answer(false, "test");
            Assert.AreEqual(CrashReportLevel.Off, consent.Level);
            Assert.AreEqual(CrashReportLevel.Off, new CrashConsent(new MemorySettingsStore()).Level, "a new profile sends nothing");
        }

        [TestMethod]
        public void AYesToTheSecondText_KeepsItsOwnReports_AndIsAskedOnceAboutTheRunReports()
        {
            // Consent saved by versions 2.8–2.9.1.
            var store = new MemorySettingsStore().With(CrashConsent.EnabledKey, true).With(CrashConsent.PcFactsKey, true)
                .With(CrashConsent.TextVersionKey, 2).With(CrashConsent.PromptShownKey, true).With(CrashConsent.QuestionVersionKey, 2);
            var consent = new CrashConsent(store);
            Assert.AreEqual(CrashReportLevel.WithPcFacts, consent.Level, "no report per run on the old text");
            Assert.IsTrue(consent.QuestionOwed);
            consent.QuestionClosed();
            Assert.IsFalse(consent.QuestionOwed);
            Assert.AreEqual(CrashReportLevel.WithPcFacts, consent.Level);
        }

        [TestMethod]
        public void ANoToTheNewText_StaysANo_AfterAnOldVersionTicksTheBox()
        {
            var store = new MemorySettingsStore();
            var consent = new CrashConsent(store);
            consent.Answer(false, "test");
            store.Set(CrashConsent.EnabledKey, true); // Rolling back to 2.7.0 writes only the enabled key.
            Assert.AreEqual(CrashReportLevel.ErrorsOnly, consent.Level, "a yes to the old text only: no PC facts");
        }

        [TestMethod]
        public void FirstRunSetup_TicksTheBoxOnlyForAYesToTheCurrentText()
        {
            var old = new CrashConsent(new MemorySettingsStore().With(CrashConsent.EnabledKey, true).With(CrashConsent.PromptShownKey, true));
            Assert.IsFalse(old.SetupBoxTicked(rerun: false), "an old yes is not a yes to the text beside the box");
            Assert.IsTrue(old.SetupBoxTicked(rerun: true), "a rerun shows what is sent now and answers only a change");

            var current = new CrashConsent(new MemorySettingsStore());
            current.Answer(true, "test");
            Assert.IsTrue(current.SetupBoxTicked(rerun: false));
        }
    }
}
