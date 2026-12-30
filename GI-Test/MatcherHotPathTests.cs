using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using GI_Subtitles.Services.Translation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class MatcherHotPathTests
    {
        private static Dictionary<string, string> Corpus(int n, string prefix, int seed = 7)
        {
            var rand = new Random(seed);
            var dict = new Dictionary<string, string>(n, StringComparer.Ordinal);
            for (int i = 0; i < n; i++)
            {
                // Restrict the corpus to a–m so x, y, z and w cannot share an n-gram with it.
                var tail = new char[6];
                for (int j = 0; j < tail.Length; j++) tail[j] = (char)('a' + rand.Next(13));
                string key = prefix + " " + new string(tail) + " " + i.ToString("D5");
                dict[key] = "PL:" + i;
            }
            return dict;
        }

        [TestMethod]
        public void HeaderSeparated_LeavesHeaderEmpty_AndStillTranslatesBody()
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Paimon"] = "Paimon",
                ["Let's head back to Mondstadt before it gets dark."] =
                    "Wracajmy do Mondstadt, zanim się ściemni.",
            };

            var matcher = new OptimizedMatcher(dict, "EN");
            {
                var result = matcher.FindMatchWithHeaderSeparated(
                    "Paimon\nLet's head back to Mondstadt before it gets dark.", out string key);

                Assert.AreEqual("", result.Header ?? "",
                    "Header must stay empty — every caller discards it, and producing one " +
                    "forces a full-corpus exact-lookup index to be built mid-session.");
                Assert.AreEqual("Wracajmy do Mondstadt, zanim się ściemni.", result.Content);
                Assert.AreEqual("Let's head back to Mondstadt before it gets dark.", key);
            }
        }

        [TestMethod]
        public void HeaderSeparated_SingleLine_MatchesWholeLine()
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["The wind is picking up again."] = "Wiatr znowu się wzmaga.",
            };

            var matcher = new OptimizedMatcher(dict, "EN");
            {
                var result = matcher.FindMatchWithHeaderSeparated(
                    "The wind is picking up again.", out string key);

                Assert.AreEqual("", result.Header ?? "");
                Assert.AreEqual("Wiatr znowu się wzmaga.", result.Content);
                Assert.AreEqual("The wind is picking up again.", key);
            }
        }

        // Missing lines on patch day must not match unrelated dialogue.
        [TestMethod]
        [DataRow("Not yet.", "Not me.")]
        [DataRow("That's Yvonne for you.", "That's family for you.")]
        [DataRow("The Yinglungs did it...", "The Yinglungs analyzed the info and plotted a path that he might have used...")]
        [DataRow("I really tried my best...\nReporting in, boss. Your results just came in, and they are not good.", "I really tried my best...")]
        [DataRow("What is it, Perlica?", "Hoo... They just won't give up. What is it, Perlica? Thinking about something?")]
        [DataRow("Luka\nI think so.", "Luka, I think you should have accepted Miss Topaz's help...")] // the speaker's name on top
        public void LineThePackDoesNotHold_ShowsNothing(string read, string nearest)
        {
            var matcher = new OptimizedMatcher(new Dictionary<string, string> { [nearest] = "PL" }, "EN");

            Assert.AreEqual("", matcher.FindMatchWithHeaderSeparated(read, out string key).Content, $"painted \"{key}\"");
        }

        // Valid lines can include OCR errors, a UID, answer choices or a custom player name.
        [TestMethod]
        [DataRow("0kay, dea!", "Okay, deal!")]
        [DataRow("ery casual.", "Very casual.")]
        [DataRow("Yes, sir.\nUID:808478654", "Yes, sir.")]
        [DataRow("Might I ask what brings y\nUID:801655553\nContinue", "Might I ask what brings you two here?")]
        [DataRow("What happened to the others?\nWho knows?\nI would rather not say.", "What happened to the others?")]
        [DataRow("Let me show you, Mika.", "Let me show you, {NICKNAME}.")]
        // The pack includes the first row alone. Its order determines candidate order.
        [DataRow("Thank you for everything.\nI wil cme bck soon.", "Thank you for everything. I will come back soon.", "Thank you for everything.", false)]
        [DataRow("Thank you for everything.\nI wil cme bck soon.", "Thank you for everything. I will come back soon.", "Thank you for everything.", true)]
        [DataRow("Follow the men", "Follow the man", "Follow them", true)] // the shorter line is not what the read starts with
        [DataRow("Where's Sunday?\nUID", "Where's Sunday?", "Where's Sunday? Did he not come back with you?", true)]
        // A short first row is first taken for a speaker's name.
        [DataRow("Oh... okay.\nWell, I'm gonna go rcport fo the nearest hcapta1n.", "Oh... okay. Well, I'm gonna go report to the nearest captain.")]
        public void ShortLineOfThePack_ReadBadly_StillShows(string read, string line, string other = null, bool otherFirst = false)
        {
            var pack = new Dictionary<string, string>();
            if (other != null && otherFirst) pack[other] = "other";
            pack[line] = "PL";
            if (other != null && !otherFirst) pack[other] = "other";
            var matcher = new OptimizedMatcher(pack, "EN");

            Assert.AreEqual("PL", matcher.FindClosestMatch(read, out _));
            Assert.AreEqual("PL", matcher.FindMatchWithHeaderSeparated(read, out _).Content, "no speaker name on screen");
        }

        // Give each prefix one continuation because the matcher rejects ambiguous prefixes.

        [TestMethod]
        public void Fallback_AllGramsOverCap_UnionUnderBudget_StillMatches()
        {
            // At 2,101 keys the bucket exceeds the 2,000-key primary cap but fits the fallback budget.
            var dict = new Dictionary<string, string>(2101, StringComparer.Ordinal);
            for (int i = 0; i < 2100; i++) dict["zz abcd " + i.ToString("D5")] = "PL:" + i;
            dict["abcd and the rest"] = "PL:unique";

            var matcher = new OptimizedMatcher(dict, "EN");
            {
                string value = matcher.FindClosestMatch("abcd", out string key);

                Assert.AreEqual("PL:unique", value,
                    "The fallback must still produce a candidate when every gram is over cap.");
                Assert.AreEqual("abcd and the rest", key);
            }
        }

        [TestMethod]
        public void Fallback_AllGramsOverCap_UnionOverBudget_StillMatches()
        {
            // With 32 buckets of 2,101 keys the fallback prioritizes rare grams. The target occurs in every bucket.
            const string phrase = "the quick brown fox jumps over the lazy dog";
            var dict = new Dictionary<string, string>(2101, StringComparer.Ordinal);
            for (int i = 0; i < 2100; i++) dict["so " + phrase + " " + i.ToString("D5")] = "PL:" + i;
            dict[phrase + " twice"] = "PL:unique";

            var matcher = new OptimizedMatcher(dict, "EN");
            {
                string value = matcher.FindClosestMatch(phrase, out string key);

                Assert.AreEqual("PL:unique", value,
                    "Budget-capped fallback dropped the whole candidate set.");
                Assert.AreEqual(phrase + " twice", key);
            }
        }

        [TestMethod]
        public void Fallback_DoesNotStarveWhenASingleBucketExceedsTheBudget()
        {
            // A lone bucket wider than the entire budget must still be admitted;
            // returning nothing would be worse than doing the work.
            var dict = new Dictionary<string, string>(9001, StringComparer.Ordinal);
            for (int i = 0; i < 9000; i++) dict["zz wxyz " + i.ToString("D5")] = "PL:" + i;
            dict["wxyz is the only line that starts this way"] = "PL:unique";

            var matcher = new OptimizedMatcher(dict, "EN");
            {
                string value = matcher.FindClosestMatch("wxyz", out string key);

                Assert.AreEqual("PL:unique", value);
                Assert.AreEqual("wxyz is the only line that starts this way", key);
            }
        }

        [TestMethod]
        public void CandidateScratch_IsClearedBetweenCalls()
        {
            var dict = Corpus(400, "Blind held man ran along");

            var matcher = new OptimizedMatcher(dict, "EN");
            {
                string firstKey = null;
                foreach (var k in dict.Keys) { firstKey = k; break; }

                string hit = matcher.FindClosestMatch(firstKey, out _);
                Assert.IsFalse(string.IsNullOrEmpty(hit), "Exact key should match.");

                // A hit on these absent grams would expose candidates left over from the previous call.
                string miss = matcher.FindClosestMatch("xyzwxyzwxyzwxyzwxyzwxyzw", out string missKey);

                Assert.AreEqual("", miss ?? "", "Stale candidates leaked into the next call.");
                Assert.AreEqual("", missKey ?? "");
            }
        }

        [TestMethod]
        public void CandidateScratch_ConcurrentCallsAgreeWithSingleThreadedResults()
        {
            var dict = Corpus(600, "A traveler walks the road to Sumeru", seed: 41);
            var keys = new List<string>(dict.Keys);

            var matcher = new OptimizedMatcher(dict, "EN");
            {
                var expected = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var k in keys) expected[k] = matcher.FindClosestMatch(k, out _);

                var failures = new ConcurrentBag<string>();
                Parallel.For(0, 16, t =>
                {
                    for (int i = 0; i < 150; i++)
                    {
                        string k = keys[(i * 7 + t * 13) % keys.Count];
                        string got = matcher.FindClosestMatch(k, out _);
                        if (!string.Equals(got, expected[k], StringComparison.Ordinal))
                        {
                            failures.Add($"thread {t}: '{k}' → '{got}' (expected '{expected[k]}')");
                        }
                    }
                });

                Assert.AreEqual(0, failures.Count,
                    "Per-thread candidate scratch raced: " + string.Join(" | ", failures));
            }
        }

        [TestMethod]
        public void CandidateScratch_SurvivesAnOversizedCallOnTheSameThread()
        {
            // A pathological input grows the scratch past its retention limit; the
            // next call on the same thread must still be correct.
            var dict = new Dictionary<string, string>(20000, StringComparer.Ordinal);
            for (int i = 0; i < 20000; i++) dict["mnop" + i.ToString("D6")] = "PL:" + i;
            dict["A rare and specific line of dialogue."] = "Rzadka i konkretna kwestia.";

            var matcher = new OptimizedMatcher(dict, "EN");
            {
                matcher.FindClosestMatch("mnop", out _);

                string value = matcher.FindClosestMatch("A rare and specific line of dialogue.", out string key);
                Assert.AreEqual("Rzadka i konkretna kwestia.", value);
                Assert.AreEqual("A rare and specific line of dialogue.", key);
            }
        }

        private static SymSpellIndex TinyIndex()
        {
            var norm = new[] { "abcdefh", "zzzzzzz", "qqqqqqq" };
            return new SymSpellIndex(new LineLetters(norm, english: true));
        }

        [TestMethod]
        public void SymSpell_LongerInput_ChargesTheTrailingCharacters()
        {
            var index = TinyIndex();

            // Truncating the query hides the insertion after the substitution.
            Assert.IsTrue(index.TryFindMatch("abcdefgx", out int idx, out int dist));
            Assert.AreEqual(0, idx);
            Assert.AreEqual(2, dist,
                "Stage 0 must charge the input's trailing character, not drop it.");
        }

        [TestMethod]
        public void SymSpell_RejectsWhenTheUntruncatedDistanceExceedsTheLimit()
        {
            var index = TinyIndex();

            // Missing both insertions turns distance 3 into a near-exact hit and skips the later matching stages.
            Assert.IsFalse(index.TryFindMatch("abcdefgxy", out _, out _),
                "A distance-3 candidate must not be reported as a distance-1 match.");
        }

        [TestMethod]
        public void SymSpell_ShorterInput_KeepsPrefixSemantics()
        {
            var index = TinyIndex();

            // Typewriter capture: a partial line is a legitimate prefix of the full
            // key and the unseen tail must stay uncharged.
            Assert.IsTrue(index.TryFindMatch("abcde", out int idx, out int dist));
            Assert.AreEqual(0, idx);
            Assert.AreEqual(0, dist);
        }

        [TestMethod]
        public void SymSpell_ExactInput_IsDistanceZero()
        {
            var index = TinyIndex();

            Assert.IsTrue(index.TryFindMatch("abcdefh", out int idx, out int dist));
            Assert.AreEqual(0, idx);
            Assert.AreEqual(0, dist);
        }
    }
}
