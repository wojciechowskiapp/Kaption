using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Security;
using GI_Subtitles.Services.Translation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    /// <summary>
    /// A new pack loads in the running process (.plan/in-progress/NO-RESTART-RELOAD.md): the build is the start's own
    /// (TranslationStackBuilder), the running dictionary, matcher and context stay in use until the new ones are
    /// ready, and then change in one step. A real pack on disk, a real dialogue context, the real resolver.
    /// </summary>
    [TestClass]
    public class TranslationReloadTests
    {
        private const string RootLine = "Lets head down to the harbor";
        private const string BranchA = "The wind is picking up and the ships are leaving early";
        private const string BranchB = "The wind is picking up but I would rather stay here";
        private const string Npc = "Katheryne";

        private string _game;
        private string _graphDir;
        private IFileProtectionService _protection;
        private FileProtectionHelper _helper;

        [TestInitialize]
        public void Setup()
        {
            _game = "ReloadTest_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            _graphDir = Path.Combine(Path.GetTempPath(), "TranslationReloadTests_" + Guid.NewGuid().ToString("N"));
            _protection = TestProtection.Create();
            _helper = new FileProtectionHelper(_protection);
            GameDataPaths.EnsureGameDir(_game);
            // The input TextMap only has to exist: a pre-merged pack carries its own English keys.
            File.WriteAllText(GameDataPaths.TextMapJson(_game, "EN"), "{\"1\":\"x\"}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { if (Directory.Exists(GameDataPaths.GameDir(_game))) Directory.Delete(GameDataPaths.GameDir(_game), true); } catch { /* best-effort */ }
            try { if (Directory.Exists(_graphDir)) Directory.Delete(_graphDir, true); } catch { /* best-effort */ }
        }

        /// <summary>What the server's sync leaves behind: the new pack, and the caches of the old one removed.</summary>
        private void InstallPack(string a, string b)
        {
            var pack = new Dictionary<string, string> { [RootLine] = "Chodźmy do portu", [BranchA] = a, [BranchB] = b };
            _helper.SaveDictionary(pack, GameDataPaths.TextMapJson(_game, "PL"), "PL");
            GameDataUpdateService.InvalidateDownstreamCaches(GameDataPaths.GameDir(_game), "PL", preserveTargetGisub: true);
        }

        private TranslationStackRequest Request(bool live = true) => new()
        {
            Game = _game,
            InputLanguage = "EN",
            OutputLanguage = "PL",
            UserName = "Traveler",
            Live = live,
            ProtectionHelper = _helper,
            ProtectionService = _protection,
            GameDirectory = GameDataPaths.GameDir(_game),
        };

        /// <summary>A real context over a four-node graph; its hot cache is filled from the running dictionary.</summary>
        private NormalizedDialogueContext LoadContext(Dictionary<string, string> running)
        {
            Directory.CreateDirectory(_graphDir);
            File.WriteAllText(Path.Combine(_graphDir, "DialogGraph.json"),
                "{\"1\":{\"h\":1,\"nh\":0,\"n\":[2,3],\"rt\":\"NPC\",\"ri\":\"npc-a\"}," +
                "\"2\":{\"h\":2,\"nh\":0,\"n\":[],\"rt\":\"NPC\",\"ri\":\"npc-a\"}," +
                "\"3\":{\"h\":3,\"nh\":0,\"n\":[],\"rt\":\"NPC\",\"ri\":\"npc-a\"}}");
            File.WriteAllText(Path.Combine(_graphDir, "TextMapEN.json"),
                $"{{\"1\":\"{RootLine}\",\"2\":\"{BranchA}\",\"3\":\"{BranchB}\"}}");
            var engine = new NormalizedDialogueContext();
            engine.Load(_graphDir, Path.Combine(_graphDir, "TextMapEN.json"));
            engine.SetCurrentDialog(1, running);
            return engine;
        }

        [TestMethod]
        public void Build_ReadsThePackIntoADictionaryAndAMatcher()
        {
            InstallPack("Wiatr się wzmaga i statki odpływają", "Wiatr się wzmaga, ale wolę zostać");

            var stack = TranslationStackBuilder.Build(Request());
            using var matcher = stack.Matcher;

            Assert.AreEqual(3, stack.Dictionary.Count);
            var resolved = new SubtitleResolver().Resolve(BranchA, "", null, matcher, stack.Dictionary);
            Assert.AreEqual("Wiatr się wzmaga i statki odpływają", resolved.Content);
        }

        [TestMethod]
        public void Reload_KeepsTranslatingWhileTheNewPackBuilds_ThenPaintsTheNewLineNotTheCachedOne()
        {
            InstallPack("stary A", "stary B");
            var running = TranslationStackBuilder.Build(Request());
            IGameDialogueContext context = LoadContext(running.Dictionary);
            var dictionary = running.Dictionary;
            var matcher = running.Matcher;
            var resolver = new SubtitleResolver();

            // The player is mid-conversation: the line on screen was matched, and the context has cached the lines that can
            // follow it, in the old pack's Polish.
            Assert.AreEqual("Chodźmy do portu", resolver.Resolve(RootLine, Npc, context, matcher, dictionary).Content);

            // A download finishes: the new pack is on disk and the build runs off the reading loop.
            InstallPack("nowy A", "nowy B");
            using var release = new ManualResetEventSlim();
            Task<BuiltStack> build = Task.Run(() =>
            {
                release.Wait(TimeSpan.FromSeconds(60));
                return TranslationStackBuilder.Build(Request());
            });
            try
            {
                // The reload is pending and has not started: ticks paint from the running stack, nothing emptied.
                Assert.IsFalse(build.IsCompleted);
                for (int tick = 0; tick < 5; tick++)
                    Assert.AreEqual("Chodźmy do portu", resolver.Resolve(RootLine, Npc, context, matcher, dictionary).Content);
                release.Set();
                // And while it runs.
                var deadline = DateTime.UtcNow.AddSeconds(60);
                while (!build.IsCompleted && DateTime.UtcNow < deadline)
                    Assert.AreEqual("Chodźmy do portu", resolver.Resolve(RootLine, Npc, context, matcher, dictionary).Content);
                Assert.IsTrue(build.IsCompleted, "the build did not finish");
            }
            finally
            {
                release.Set();   // never leave the worker waiting if an assertion above threw
            }

            // The swap: one step, between two ticks.
            var next = build.GetAwaiter().GetResult();
            var retired = TranslationStackSwap.Swap(ref dictionary, ref matcher, ref context, next, newContext: null, resetStayingContext: true);

            Assert.AreSame(running.Matcher, retired);
            Assert.AreSame(next.Dictionary, dictionary);
            var after = resolver.Resolve(BranchA, Npc, context, matcher, dictionary);
            Assert.AreEqual("nowy A", after.Content, "the new pack's line, not the old one the context had cached");
            Assert.AreEqual(ResolutionSource.Matcher, after.Source);

            retired.Dispose();
            matcher.Dispose();
        }
    }
}
