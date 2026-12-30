// Buffering a whole 60 MB TextMap can consume hundreds of MB of temporary heap.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Translation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class DialogueContextStreamingParseTests
    {
        private const int SyntheticTextMapEntries = 10_000;

        // Unicode punctuation and escapes model HoYo TextMap entries.
        private static byte[] BuildSyntheticTextMap(int entryCount)
        {
            var sb = new StringBuilder(entryCount * 64);
            sb.Append('{');
            for (int i = 0; i < entryCount; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(i).Append("\":\"Line_").Append(i)
                  .Append(" — quoted \\\"value\\\" and curly \\u201cquote\\u201d, length ")
                  .Append((i * 7) % 127).Append("\"");
            }
            sb.Append('}');
            return Encoding.UTF8.GetBytes(sb.ToString());
        }

        private static string SyntheticLine(int i) =>
            $"Line_{i} — quoted \"value\" and curly “quote”, length {(i * 7) % 127}";

        // On 10,000 synthetic entries the streaming reader allocated 2,620,776 bytes versus 5,583,416 for JObject.
        [TestMethod]
        public void StreamingParse_ReadsEveryEntryOfASyntheticTextMap()
        {
            byte[] json = BuildSyntheticTextMap(SyntheticTextMapEntries);

            Dictionary<string, string> dict;
            using (var ms = new MemoryStream(json, writable: false))
            {
                dict = VoiceContentHelper.StreamFlatJsonDictionary(
                    ms, flattenWrappedObjects: false, entryCapacityHint: SyntheticTextMapEntries);
            }

            Assert.AreEqual(SyntheticTextMapEntries, dict.Count);
            for (int i = 0; i < SyntheticTextMapEntries; i++)
            {
                Assert.IsTrue(dict.TryGetValue(i.ToString(), out var v), $"Streaming parse missing key {i}");
                Assert.AreEqual(SyntheticLine(i), v, $"Value mismatch at key {i}");
            }
        }

        [TestMethod]
        public void LoadCore_StreamingParse_PopulatesInlineEnText()
        {
            string tempDir = Path.Combine(Path.GetTempPath(),
                "StreamingParseTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // Omit the optional NPC, talk and quest indexes to exercise the loader's fallbacks.
                var graph = new StringBuilder();
                graph.Append('{');
                for (int i = 1; i <= 50; i++)
                {
                    if (i > 1) graph.Append(',');
                    string next = i < 50 ? $"[{i + 1}]" : "[]";
                    graph.Append($"\"{i}\":{{\"h\":{i},\"nh\":0,\"n\":{next},\"rt\":\"NPC\",\"ri\":\"npc-{i % 5}\"}}");
                }
                graph.Append('}');
                File.WriteAllText(Path.Combine(tempDir, "DialogGraph.json"), graph.ToString());

                var textMap = new StringBuilder();
                textMap.Append('{');
                for (int i = 1; i <= 50; i++)
                {
                    if (i > 1) textMap.Append(',');
                    textMap.Append(i == 17 ? "\"17\":{\"value\":\"Line_17\"}" : $"\"{i}\":\"Line_{i}\""); // a merged map holds both shapes
                }
                textMap.Append('}');
                string textMapPath = Path.Combine(tempDir, "TextMapEN.json");
                File.WriteAllText(textMapPath, textMap.ToString());

                var engine = new NormalizedDialogueContext();
                engine.Load(tempDir, textMapPath);
                engine.ForceLoadForTests();

                Assert.IsTrue(engine.IsFullyLoaded,
                    "LoadCore must complete under the streaming TextMapEN path");

                // Reverse lookup depends on the parsed text being inlined on each node.
                long nodeId = engine.FindNodeByText("Line_17");
                Assert.AreEqual(17L, nodeId,
                    "Streaming parse should inline EnText so FindNodeByText resolves");
                Assert.IsTrue(engine.CanVouchForLines);

                // Damaged after line 20: a line the graph never read must not be refused as "not dialogue".
                File.WriteAllText(textMapPath, textMap.ToString().Replace("\"21\":", "\"21\" "));
                engine = new NormalizedDialogueContext();
                engine.Load(tempDir, textMapPath);
                Assert.AreEqual(17L, engine.FindNodeByText("Line_17")); // the lookup builds the graph
                Assert.IsFalse(engine.CanVouchForLines);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        // A truncated download should retain every complete entry before the cut.
        [TestMethod]
        public void StreamingParse_Tolerates_TruncatedInput()
        {
            byte[] json = Encoding.UTF8.GetBytes(
                "{\"1\":\"alpha\",\"2\":\"beta\",\"3\":\"gam");

            Dictionary<string, string> dict;
            using (var ms = new MemoryStream(json, writable: false))
            {
                dict = VoiceContentHelper.StreamFlatJsonDictionary(
                    ms, flattenWrappedObjects: false, entryCapacityHint: 0);
            }

            Assert.IsTrue(dict.ContainsKey("1"));
            Assert.AreEqual("alpha", dict["1"]);
            Assert.IsTrue(dict.ContainsKey("2"));
            Assert.AreEqual("beta", dict["2"]);
            Assert.IsFalse(dict.ContainsKey("3"),
                "Truncated value must not materialize a partial string");
        }

        [TestMethod]
        public void StreamingParse_HandlesUnicodeAndEscapes()
        {
            byte[] json = Encoding.UTF8.GetBytes(
                "{\"k1\":\"tab\\there\",\"k2\":\"newline\\nhere\",\"k3\":\"quote\\\"inside\"," +
                "\"k4\":\"emoji\\uD83D\\uDE00done\",\"k5\":\"kanji-日本語\"}");

            Dictionary<string, string> dict;
            using (var ms = new MemoryStream(json, writable: false))
            {
                dict = VoiceContentHelper.StreamFlatJsonDictionary(
                    ms, flattenWrappedObjects: false, entryCapacityHint: 0);
            }

            Assert.AreEqual("tab\there", dict["k1"]);
            Assert.AreEqual("newline\nhere", dict["k2"]);
            Assert.AreEqual("quote\"inside", dict["k3"]);
            Assert.AreEqual("emoji😀done", dict["k4"]);
            Assert.AreEqual("kanji-日本語", dict["k5"]);
        }

        [TestMethod]
        public void StreamingParse_HandlesEmptyObject()
        {
            byte[] json = Encoding.UTF8.GetBytes("{}");

            Dictionary<string, string> dict;
            using (var ms = new MemoryStream(json, writable: false))
            {
                dict = VoiceContentHelper.StreamFlatJsonDictionary(
                    ms, flattenWrappedObjects: false, entryCapacityHint: 0);
            }
            Assert.IsNotNull(dict);
            Assert.AreEqual(0, dict.Count);
        }

        public TestContext TestContext { get; set; }
    }
}
