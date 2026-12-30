using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using GI_Subtitles.Services.Startup;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // A second launch must spare the instance showing subtitles and instances in other Windows sessions.
    [TestClass]
    public class SingleInstanceTests
    {
        [TestMethod]
        public void RecoveryRejectsTheSameExecutableNameInAnotherInstallation()
        {
            using var self = Process.GetCurrentProcess();
            string path = Environment.ProcessPath;
            Assert.IsTrue(SingleInstance.Runs(self, path));
            Assert.IsFalse(SingleInstance.Runs(self, System.IO.Path.Combine(System.IO.Path.GetTempPath(), "another", System.IO.Path.GetFileName(path))));
            Assert.IsFalse(SingleInstance.Runs(self, null));
        }

        [TestMethod]
        public void ClicksAtTheSameMoment_AllReachTheRunningCopy_AndNoneReplacesIt()
        {
            string name = "Kaption-Test-" + Guid.NewGuid().ToString("N");
            int shown = 0, replaced = 0;
            bool windowThreadRuns = false;
            SingleInstance Copy() => new(name, answer =>
            {
                Interlocked.Increment(ref shown);
                if (Volatile.Read(ref windowThreadRuns)) answer();
            }, () => { Interlocked.Increment(ref replaced); return []; });
            using var running = Copy();
            Assert.AreEqual(StartClaim.Running, running.Claim(quiet: false, restarted: false));

            // A busy startup window can take seconds to answer a double click.
            CollectionAssert.AreEqual(new[] { StartClaim.HandedOver }, Click(1));
            Volatile.Write(ref windowThreadRuns, true);
            running.Started();

            CollectionAssert.AreEqual(Enumerable.Repeat(StartClaim.HandedOver, 6).ToArray(), Click(6));
            Assert.AreEqual(0, replaced, "a start tried to replace a copy that answers");
            Assert.IsTrue(shown > 0, "the running copy was not asked to show its window");

            StartClaim[] Click(int times)   // each on a thread of its own: a thread may take a mutex it holds again
            {
                var results = new StartClaim[times];
                var clicks = Enumerable.Range(0, times)
                    .Select(i => new Thread(() => results[i] = Copy().Claim(quiet: false, restarted: false))).ToList();
                clicks.ForEach(t => t.Start());
                clicks.ForEach(t => t.Join());
                return results;
            }
        }

        [TestMethod]
        public void OnlyCopiesOfThisWindowsSession_AreEverReplaced()
        {
            // svchost runs in the services' session on every PC, as another user's Kaption would.
            using var self = Process.GetCurrentProcess();
            if (!Process.GetProcessesByName("svchost").Any(p => p.SessionId != self.SessionId))
                Assert.Inconclusive("this test runs in the only session that has the process");
            Assert.IsTrue(SingleInstance.OtherCopies("svchost").All(p => p.SessionId == self.SessionId));
        }
    }
}
