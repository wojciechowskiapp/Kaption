using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class TranslationReloaderTests
    {
        [TestMethod]
        public async Task RequestsDuringAReload_RunOnceAfterIt_WithTheWiderScope()
        {
            var gate = new TaskCompletionSource();
            var runs = new List<(TranslationReloadScope Scope, string Reason)>();
            var reloader = new TranslationReloader(async (scope, reason) =>
            {
                runs.Add((scope, reason));
                if (runs.Count == 1) await gate.Task;
                return true;
            });

            Task first = reloader.RequestAsync(TranslationReloadScope.Pack, "download");
            // Three more land while the first build runs: a dialogue rebuild among them must not be shrunk by a later pack-only one.
            Task second = reloader.RequestAsync(TranslationReloadScope.Pack, "row click");
            Task third = reloader.RequestAsync(TranslationReloadScope.PackAndDialogue, "TextMap refreshed");
            Task fourth = reloader.RequestAsync(TranslationReloadScope.Pack, "another download");
            Assert.IsTrue(reloader.IsRunning);
            Assert.AreEqual(1, runs.Count);

            gate.SetResult();
            await Task.WhenAll(first, second, third, fourth);

            Assert.AreEqual(2, runs.Count, "four requests, two builds: the one running and one for everything that queued");
            Assert.AreEqual(TranslationReloadScope.PackAndDialogue, runs[1].Scope);
            Assert.IsFalse(reloader.IsRunning);
        }

        [TestMethod]
        public async Task AFailedReload_DoesNotWedgeTheNextOne()
        {
            int calls = 0;
            var reloader = new TranslationReloader((scope, reason) =>
            {
                calls++;
                if (calls == 1) throw new InvalidOperationException("the pack could not be read");
                return Task.FromResult(true);
            });

            await reloader.RequestAsync(TranslationReloadScope.Pack, "first");
            Assert.IsFalse(reloader.IsRunning);
            await reloader.RequestAsync(TranslationReloadScope.Pack, "second");

            Assert.AreEqual(2, calls);
        }

        [TestMethod]
        public void OnlyANewGameText_RebuildsTheDialogueContext()
        {
            // The dialogue graph reads TextMapEN: a refreshed pack leaves it as it is, a refreshed English text does not.
            Assert.AreEqual(TranslationReloadScope.Pack, SettingsWindow.ScopeFor(new[] { ("genshin", "PL") }));
            Assert.AreEqual(TranslationReloadScope.PackAndDialogue, SettingsWindow.ScopeFor(new[] { ("genshin", "PL"), ("genshin", "en") }));
        }

        [TestMethod]
        public void ABigPackOnATightPC_IsLeftToARestart()
        {
            const long Gb = 1024L * 1024 * 1024;
            Assert.IsFalse(ReloadMemoryGuard.Fits(552_000, 4 * Gb), "Genshin's pack peaks near 5 GB beside the running stack");
            Assert.IsTrue(ReloadMemoryGuard.Fits(552_000, 8 * Gb));
            Assert.IsTrue(ReloadMemoryGuard.Fits(40_000, 2 * Gb), "a small game's pack always fits");
            Assert.IsFalse(ReloadMemoryGuard.Fits(40_000, 0), "Windows not saying how much is free (AvailableBytes returns 0) leaves it to a restart");
        }

        [TestMethod]
        public async Task ADialogueRebuildThatWasNotApplied_IsOwedUntilOneIs()
        {
            var runs = new List<TranslationReloadScope>();
            var reloader = new TranslationReloader((scope, reason) =>
            {
                runs.Add(scope);
                return Task.FromResult(runs.Count > 1);   // the first run applies nothing (left to a restart, superseded)
            });

            await reloader.RequestAsync(TranslationReloadScope.PackAndDialogue, "TextMap refreshed");
            // Long after, with nothing queued: a pack-only request must not settle the change with the old graph in place.
            await reloader.RequestAsync(TranslationReloadScope.Pack, "pack downloaded");
            await reloader.RequestAsync(TranslationReloadScope.Pack, "another download");

            CollectionAssert.AreEqual(
                new[] { TranslationReloadScope.PackAndDialogue, TranslationReloadScope.PackAndDialogue, TranslationReloadScope.Pack }, runs,
                "the graph is owed until a run that built it applied");
        }
    }
}
