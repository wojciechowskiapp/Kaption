// Genshin's full TextMapEN takes 90–110 MB. Only hashes needed at runtime should remain after loading.
// GC measurements vary by about 10%, so check lookup results instead of asserting a byte count.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using GI_Subtitles.Services.Translation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class DialogueContextRamOptimizationTests
    {
        private string _tempDir;
        private string _textMapEnPath;

        // Nodes inline hashes 1–1000. Hashes 5000–6000 exist only in the synthetic TextMap.
        private const int ReferencedCount = 1000;
        private const int UnreferencedFiller = 1001; // 5000..6000 inclusive

        [TestInitialize]
        public void Setup()
        {
            _tempDir = Path.Combine(Path.GetTempPath(),
                "DialogueContextRamOpt_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);

            var graphSb = new StringBuilder();
            graphSb.Append('{');
            for (int i = 1; i <= ReferencedCount; i++)
            {
                if (i > 1) graphSb.Append(',');
                string next = i < ReferencedCount ? $"[{i + 1}]" : "[]";
                graphSb.Append(
                    $"\"{i}\":{{\"h\":{i},\"nh\":0,\"n\":{next},\"rt\":\"NPC\",\"ri\":\"npc-{i % 10}\"}}");
            }
            graphSb.Append('}');
            File.WriteAllText(Path.Combine(_tempDir, "DialogGraph.json"), graphSb.ToString());

            var textMapSb = new StringBuilder();
            textMapSb.Append('{');
            bool first = true;
            for (int i = 1; i <= ReferencedCount; i++)
            {
                if (!first) textMapSb.Append(',');
                first = false;
                textMapSb.Append($"\"{i}\":\"Line_{i}\"");
            }
            for (int i = 5000; i < 5000 + UnreferencedFiller; i++)
            {
                textMapSb.Append(',');
                // Long filler strings make the memory difference visible above GC noise.
                textMapSb.Append(
                    $"\"{i}\":\"Filler line {i} — this string is only present in the full TextMapEN and has NO inbound reference from the graph or quest index.\"");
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

        [TestMethod]
        [TestCategory("Performance")]
        public void LoadCore_DropsUnreferencedTextMapEntries()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long baseline = GC.GetTotalMemory(forceFullCollection: true);

            var engine = new NormalizedDialogueContext();
            engine.Load(_tempDir, _textMapEnPath);
            engine.ForceLoadForTests();

            Assert.IsTrue(engine.IsFullyLoaded,
                "Engine should materialise under ForceLoadForTests");

            long afterFullLoad = GC.GetTotalMemory(forceFullCollection: true);
            long loadedCost = afterFullLoad - baseline;
            Trace.WriteLine(
                $"[RAM-OPT] resident after load: {loadedCost:N0} bytes " +
                $"(dataset had {ReferencedCount} referenced + {UnreferencedFiller} unreferenced entries).");

            // DialogueContextBase implements the accessor explicitly.
            IDialogueGraphAccessor accessor = (IDialogueGraphAccessor)engine;

            // Reverse lookup must still find text stored directly on the node.
            long node42 = engine.FindNodeByText("Line_42");
            Assert.AreEqual(42, node42,
                "Referenced hash 42 must resolve through the inlined EnText path");

            // Hash 5050 exists on disk but no quest or node uses it.
            bool unreferencedPresent = accessor.TryGetTextMapValue("5050", out _);
            Assert.IsFalse(unreferencedPresent,
                "Unreferenced TextMap hash 5050 must NOT be in the slim residual " +
                "— if it resolves, the full TextMapEN is still resident, which " +
                "is exactly what phase-3 #5 was supposed to eliminate.");

            // Hash 99999 is absent even on disk.
            bool absentPresent = accessor.TryGetTextMapValue("99999", out _);
            Assert.IsFalse(absentPresent,
                "Truly-absent hash 99999 must return false");
        }

        [TestMethod]
        [TestCategory("Performance")]
        public void InlinedEnText_PreservesChainPredictionCorrectness()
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
                "Synthetic straight chain must expose a single-chain prediction");

            var pred = engine.GetSingleChainPrediction();
            Assert.IsNotNull(pred);
            Assert.AreEqual("Line_2", pred.Value.EnText,
                "EnText on the prediction should match the inlined node text");
            Assert.AreEqual("PL_Line_2", pred.Value.Translation);
        }

    }
}
