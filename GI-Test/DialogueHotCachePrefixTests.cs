// A partial typewriter line can match multiple branches. Defer ambiguous prefixes to the full matcher.
// The root's edge order controls insertion order in the synthetic chain cache.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using GI_Subtitles.Services.Translation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class DialogueHotCachePrefixTests
    {
        private const string RootLine = "Lets head down to the harbor";
        private const string BranchA = "The wind is picking up and the ships are leaving early";
        private const string BranchB = "The wind is picking up but I would rather stay here";
        private const string Unrelated = "Paimon fell asleep at the inn again";

        // Both branches share these 16 normalized characters, above the 12-character threshold.
        private const string SharedPrefixOcr = "The wind is picking";

        // By 29 normalized characters only one branch matches.
        private const string DivergedOcr = "The wind is picking up and the ships";

        private readonly List<string> _tempDirs = new List<string>();

        [TestCleanup]
        public void Cleanup()
        {
            foreach (string dir in _tempDirs)
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
                catch { }
            }
            _tempDirs.Clear();
        }

        [TestMethod]
        public void ChainPrefix_UnambiguousCandidate_StillMatches()
        {
            var engine = LoadEngine(rootNextIds: new long[] { 2, 4 });

            string result = engine.TryHotCacheMatch(
                Normalize(SharedPrefixOcr), out string matchedKey, out bool isPartial);

            Assert.AreEqual("PL_A", result,
                "Exactly one cached branch starts with this prefix — it must still match");
            Assert.AreEqual(BranchA, matchedKey);
            Assert.IsTrue(isPartial, "A prefix hit is a partial match — chain state must not advance");
            Assert.AreEqual(1, engine.HotCacheHits);
        }

        [TestMethod]
        public void ChainPrefix_AmbiguousCandidates_AreRejected()
        {
            var engine = LoadEngine(rootNextIds: new long[] { 2, 3 });

            string result = engine.TryHotCacheMatch(
                Normalize(SharedPrefixOcr), out string matchedKey, out bool isPartial);

            Assert.IsNull(result,
                "Two branches share this prefix — picking either one is a guess, not a match");
            Assert.AreEqual("", matchedKey);
            Assert.IsFalse(isPartial);
            Assert.AreEqual(0, engine.HotCacheHits);
            Assert.AreEqual(1, engine.HotCacheMisses,
                "Rejection must fall through to the caller's full matcher, counted as a miss");
        }

        [TestMethod]
        public void ChainPrefix_AmbiguousCandidates_RejectedInEitherInsertionOrder()
        {
            var forward = LoadEngine(rootNextIds: new long[] { 2, 3 });
            var reversed = LoadEngine(rootNextIds: new long[] { 3, 2 });

            string forwardResult = forward.TryHotCacheMatch(
                Normalize(SharedPrefixOcr), out string forwardKey, out _);
            string reversedResult = reversed.TryHotCacheMatch(
                Normalize(SharedPrefixOcr), out string reversedKey, out _);

            Assert.IsNull(forwardResult);
            Assert.IsNull(reversedResult);
            Assert.AreEqual(forwardKey, reversedKey);
        }

        [TestMethod]
        public void ChainPrefix_UnambiguousCandidate_MatchesInEitherInsertionOrder()
        {
            var forward = LoadEngine(rootNextIds: new long[] { 2, 4 });
            var reversed = LoadEngine(rootNextIds: new long[] { 4, 2 });

            string forwardResult = forward.TryHotCacheMatch(
                Normalize(SharedPrefixOcr), out _, out _);
            string reversedResult = reversed.TryHotCacheMatch(
                Normalize(SharedPrefixOcr), out _, out _);

            Assert.AreEqual("PL_A", forwardResult);
            Assert.AreEqual("PL_A", reversedResult);
        }

        [TestMethod]
        public void ChainPrefix_AmbiguityResolves_OnceInputDiverges()
        {
            var engine = LoadEngine(rootNextIds: new long[] { 2, 3 });

            Assert.IsNull(engine.TryHotCacheMatch(Normalize(SharedPrefixOcr), out _, out _));

            string result = engine.TryHotCacheMatch(
                Normalize(DivergedOcr), out string matchedKey, out bool isPartial);

            Assert.AreEqual("PL_A", result);
            Assert.AreEqual(BranchA, matchedKey);
            Assert.IsTrue(isPartial);
        }

        // A complete pack line must beat a similar farewell to someone else. Longer prefixes may still be typing.
        [TestMethod]
        public void Resolver_ShowsTheLineItself_NotItsNeighbourWithAnotherName()
        {
            var engine = LoadEngine(rootNextIds: new long[] { 4 });
            var pack = new Dictionary<string, string>
            {
                ["Bye, Thoma!"] = "Pa, Thoma!",
                ["Bye, Arama!"] = "Pa, Arama!",
                ["Who's that over"] = "Kto to tam",
                ["Who's that over by the old gate?"] = "Kto to stoi przy starej bramie?",
                ["Is it done yet?"] = "Gotowe?",
                ["Is it done yet? It smells good!"] = "Gotowe? Ale pachnie!",
            };
            var matcher = new OptimizedMatcher(pack, "EN");
            var resolver = new SubtitleResolver();
            string Shown(string read) => resolver.Resolve(read, "Paimon", engine, matcher, pack).Content;

            Assert.AreEqual("Pa, Thoma!", Shown("Bye, Thoma!"));
            Assert.AreEqual("Pa, Arama!", Shown("Bye, Arama!"));

            Assert.AreEqual("Kto to stoi przy starej bramie?", Shown("Who's that over by the old gate?"));
            Assert.AreEqual("Kto to stoi przy starej bramie?", Shown("Who's that over"));
            Assert.AreEqual("Gotowe? Ale pachnie!", Shown("Is it done yet? It smells good!"));
            Assert.AreEqual("Gotowe? Ale pachnie!", Shown("Is it done yet?"));
        }

        // A prediction can start with a complete line from elsewhere.
        // Choosing that line also moves the conversation.
        [TestMethod]
        public void Conversation_KeepsItsPredictedLine_WhenTheFirstSentenceIsALineElsewhere()
        {
            var lines = new Dictionary<long, (string En, string Pl, long[] Next)>
            {
                [1] = ("Did you find anything over there?", "Znalazłeś coś?", new long[] { 2 }),
                [2] = ("You're right. Let's go back to the others.", "Masz rację. Wracajmy do reszty.", new long[] { 3 }),
                [3] = ("They must be waiting for us already.", "Pewnie już na nas czekają.", new long[0]),
                [5] = ("You're right.", "Racja.", new long[] { 6 }),
                [6] = ("The soup is getting cold.", "Zupa stygnie.", new long[0]),
            };
            var engine = LoadConversation(lines);
            var pack = lines.Values.ToDictionary(l => l.En, l => l.Pl);
            var matcher = new OptimizedMatcher(pack, "EN");
            var resolver = new SubtitleResolver();
            SubtitleResolution Read(string text) => resolver.Resolve(text, "Paimon", engine, matcher, pack);

            Assert.AreEqual(lines[1].Pl, Read(lines[1].En).Content);

            var halfTyped = Read("You're right.");
            Assert.AreEqual(lines[2].Pl, halfTyped.Content);
            Assert.IsFalse(halfTyped.ChainAdvanced);
            Assert.AreEqual(lines[2].Pl, engine.GetSingleChainPrediction()?.Translation);

            Assert.AreEqual(lines[2].Pl, Read(lines[2].En).Content);
            Assert.AreEqual(lines[3].Pl, engine.GetSingleChainPrediction()?.Translation);
        }

        private static string Normalize(string ocr) => OptimizedMatcher.NormalizeInput(ocr, true);

        private NormalizedDialogueContext LoadEngine(long[] rootNextIds)
        {
            string dir = WriteSyntheticBundle(rootNextIds);
            var engine = new NormalizedDialogueContext();
            engine.Load(dir, Path.Combine(dir, "TextMapEN.json"));
            engine.SetCurrentDialog(1, new Dictionary<string, string>
            {
                { RootLine, "PL_ROOT" },
                { BranchA, "PL_A" },
                { BranchB, "PL_B" },
                { Unrelated, "PL_UNRELATED" },
            });
            return engine;
        }

        private NormalizedDialogueContext LoadConversation(Dictionary<long, (string En, string Pl, long[] Next)> lines)
        {
            string dir = WriteSyntheticBundle(Array.Empty<long>());
            void Write(string name, object value) => File.WriteAllText(Path.Combine(dir, name), JsonSerializer.Serialize(value));
            Write("DialogGraph.json", lines.ToDictionary(l => l.Key.ToString(),
                l => new { h = l.Key, nh = 0, n = l.Value.Next, rt = "NPC", ri = "npc-a" }));
            Write("NpcNames.json", new Dictionary<string, int> { ["npc-a"] = 9000 });
            var english = lines.ToDictionary(l => l.Key.ToString(), l => l.Value.En);
            english["9000"] = "Paimon";
            Write("TextMapEN.json", english);
            var engine = new NormalizedDialogueContext();
            engine.Load(dir, Path.Combine(dir, "TextMapEN.json"));
            return engine;
        }

        private string WriteSyntheticBundle(long[] rootNextIds)
        {
            string dir = Path.Combine(Path.GetTempPath(),
                "DialogueHotCachePrefixTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _tempDirs.Add(dir);

            var graph = new StringBuilder();
            graph.Append('{');
            graph.Append($"\"1\":{{\"h\":1,\"nh\":0,\"n\":[{string.Join(",", rootNextIds)}],\"rt\":\"NPC\",\"ri\":\"npc-a\"}},");
            graph.Append("\"2\":{\"h\":2,\"nh\":0,\"n\":[],\"rt\":\"NPC\",\"ri\":\"npc-a\"},");
            graph.Append("\"3\":{\"h\":3,\"nh\":0,\"n\":[],\"rt\":\"NPC\",\"ri\":\"npc-a\"},");
            graph.Append("\"4\":{\"h\":4,\"nh\":0,\"n\":[],\"rt\":\"NPC\",\"ri\":\"npc-a\"}");
            graph.Append('}');
            File.WriteAllText(Path.Combine(dir, "DialogGraph.json"), graph.ToString());

            File.WriteAllText(Path.Combine(dir, "TextMapEN.json"),
                $"{{\"1\":\"{RootLine}\",\"2\":\"{BranchA}\",\"3\":\"{BranchB}\",\"4\":\"{Unrelated}\"}}");

            return dir;
        }
    }
}
