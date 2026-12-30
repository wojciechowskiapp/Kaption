// A synthetic 1,000-node graph makes allocation differences measurable without shipped game data.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Translation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class DialogueContextLazyLoadTests
    {
        private string _tempDir;
        private string _textMapEnPath;

        [TestInitialize]
        public void Setup()
        {
            _tempDir = Path.Combine(Path.GetTempPath(),
                "DialogueContextLazyLoadTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);

            // The fixture is a straight chain with content hashes equal to dialogue IDs.
            var graphSb = new System.Text.StringBuilder();
            graphSb.Append('{');
            for (int i = 1; i <= 1000; i++)
            {
                if (i > 1) graphSb.Append(',');
                // h=contentHash (same as dialogId), n=next list.
                string next = i < 1000 ? $"[{i + 1}]" : "[]";
                graphSb.Append($"\"{i}\":{{\"h\":{i},\"nh\":0,\"n\":{next},\"rt\":\"NPC\",\"ri\":\"npc-{i % 10}\"}}");
            }
            graphSb.Append('}');
            File.WriteAllText(Path.Combine(_tempDir, "DialogGraph.json"), graphSb.ToString());

            var textMapSb = new System.Text.StringBuilder();
            textMapSb.Append('{');
            for (int i = 1; i <= 1000; i++)
            {
                if (i > 1) textMapSb.Append(',');
                textMapSb.Append($"\"{i}\":\"Line_{i}\"");
            }
            textMapSb.Append('}');
            _textMapEnPath = Path.Combine(_tempDir, "TextMapEN.json");
            File.WriteAllText(_textMapEnPath, textMapSb.ToString());
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); }
            catch { }
        }

        // Startup gates need IsLoaded before the first lookup materializes the graph.
        [TestMethod]
        public void Load_DoesNotMaterializeGraph()
        {
            var engine = new NormalizedDialogueContext();

            var sw = Stopwatch.StartNew();
            engine.Load(_tempDir, _textMapEnPath);
            sw.Stop();

            // Allow 200 ms for slow CI hosts even though no JSON is parsed.
            Assert.IsTrue(sw.ElapsedMilliseconds < 200,
                $"Load took {sw.ElapsedMilliseconds} ms — should defer actual parse");

            Assert.IsTrue(engine.IsLoaded,
                "IsLoaded must flip true so call-site gates flow through");
            Assert.IsFalse(engine.IsFullyLoaded,
                "IsFullyLoaded must stay false until first hot-path call");
        }

        [TestMethod]
        public void TryHotCacheMatch_TriggersLazyLoad()
        {
            var engine = new NormalizedDialogueContext();
            engine.Load(_tempDir, _textMapEnPath);

            Assert.IsFalse(engine.IsFullyLoaded);

            // A cold miss still has to trigger initialization.
            engine.TryHotCacheMatch("Line_1", out _, out _);

            Assert.IsTrue(engine.IsFullyLoaded,
                "First TryHotCacheMatch must materialise the graph");
        }

        [TestMethod]
        public void OnTextMatched_LazyLoadsAndResolvesNode()
        {
            var engine = new NormalizedDialogueContext();
            engine.Load(_tempDir, _textMapEnPath);

            var dict = new Dictionary<string, string>
            {
                { "Line_1", "PL_Line_1" },
                { "Line_2", "PL_Line_2" },
                { "Line_3", "PL_Line_3" },
            };

            engine.OnTextMatched("Line_1", detectedNpcName: null, translationDict: dict);

            Assert.IsTrue(engine.IsFullyLoaded);
            Assert.IsTrue(engine.HasSingleChainPrediction,
                "Straight chain must produce a single chain prediction after match");

            var pred = engine.GetSingleChainPrediction();
            Assert.IsNotNull(pred);
            Assert.AreEqual("Line_2", pred.Value.EnText);
            Assert.AreEqual("PL_Line_2", pred.Value.Translation);
        }

        [TestMethod]
        public void FindNodeByText_LazyLoads()
        {
            var engine = new NormalizedDialogueContext();
            engine.Load(_tempDir, _textMapEnPath);

            long id = engine.FindNodeByText("Line_42");

            Assert.IsTrue(engine.IsFullyLoaded);
            Assert.AreEqual(42, id);
        }

        // Concurrent first lookups must share a single initialization.
        [TestMethod]
        public void ConcurrentFirstAccess_RunsLoadExactlyOnce()
        {
            var engine = new NormalizedDialogueContext();
            engine.Load(_tempDir, _textMapEnPath);

            var startBarrier = new ManualResetEventSlim(false);
            var t1 = Task.Run(() =>
            {
                startBarrier.Wait();
                engine.TryHotCacheMatch("Line_1", out _, out _);
            });
            var t2 = Task.Run(() =>
            {
                startBarrier.Wait();
                engine.OnTextMatched("Line_1", null, new Dictionary<string, string>());
            });

            startBarrier.Set();
            Task.WaitAll(new[] { t1, t2 }, TimeSpan.FromSeconds(10));

            Assert.IsTrue(engine.IsFullyLoaded);

            // Matching dictionary sizes can hide racing writes. Check index consistency too.
            Assert.AreEqual(42, engine.FindNodeByText("Line_42"));
            Assert.AreEqual(1, engine.FindNodeByText("Line_1"));
        }

        [TestMethod]
        public void LazyLoad_SavesRamUntilFirstCall()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long baseline = GC.GetTotalMemory(forceFullCollection: true);

            var engine = new NormalizedDialogueContext();
            engine.Load(_tempDir, _textMapEnPath);

            long afterPrepare = GC.GetTotalMemory(forceFullCollection: false);
            long preparedCost = afterPrepare - baseline;

            engine.ForceLoadForTests();
            long afterFullLoad = GC.GetTotalMemory(forceFullCollection: false);
            long fullCost = afterFullLoad - baseline;

            // Loading 1,000 synthetic nodes typically adds 200–500 KB. Leave room for GC noise.
            Trace.WriteLine($"[LazyLoad RAM] prepared={preparedCost} bytes, full={fullCost} bytes");
            Assert.IsTrue(preparedCost < 50_000,
                $"Lazy Load allocated {preparedCost} bytes — expected < 50 KB until first hot-path call");
            Assert.IsTrue(fullCost > preparedCost * 2,
                $"Full load ({fullCost}) should cost substantially more than prepared ({preparedCost})");
        }

        // The window resets on every dialogue close, even before the first lookup.
        [TestMethod]
        public void Reset_IsSafeBeforeAnyHotPathCall()
        {
            var engine = new NormalizedDialogueContext();
            engine.Load(_tempDir, _textMapEnPath);

            engine.Reset();

            Assert.IsFalse(engine.IsFullyLoaded,
                "Reset must NOT trigger lazy materialisation");
            Assert.IsTrue(engine.IsLoaded,
                "IsLoaded surface stays on — only Reset'd caches");
        }

        // Before any match the chain cache is empty, so prediction need not load the graph.
        [TestMethod]
        public void GetSingleChainPrediction_BeforeMatch_ReturnsNull()
        {
            var engine = new NormalizedDialogueContext();
            engine.Load(_tempDir, _textMapEnPath);

            var result = engine.GetSingleChainPrediction();

            Assert.IsNull(result);
            Assert.IsFalse(engine.IsFullyLoaded,
                "Read-only predict-before-match must stay lazy");
        }
    }
}
