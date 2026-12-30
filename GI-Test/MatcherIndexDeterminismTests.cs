using System;
using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Services.Translation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // Parallel index construction must preserve tie order so the same line wins after every restart.
    [TestClass]
    public class MatcherIndexDeterminismTests
    {
        // Enough letters that English takes its large layout and the work is shared out.
        private static string[] Lines(bool english, int count = 26_000)
        {
            string[] words = english
                ? ["though", "you", "made", "no", "promises", "the", "wind", "is", "picking", "up", "again", "talk", "to", "swan", "2nd"]
                : ["风", "起了", "旅行者", "我们", "走吧", "派蒙", "蒙德", "的", "酒馆", "今天", "没有", "开门"];
            var random = new Random(5);
            return Enumerable.Range(0, count).Select(i => i % 997 == 0 ? "" : i % 501 == 0 ? words[0][..1]
                : string.Concat(Enumerable.Range(0, english ? 18 : 6).Select(_ => words[random.Next(words.Length)])) + (english ? i.ToString() : ""))
                .ToArray();
        }

        [TestMethod]
        [DataRow(true, 26_000)]
        [DataRow(true, 300)]
        [DataRow(false, 26_000)]
        public void EveryRunOfLetters_NamesItsLines_InOrder_WhateverTheThreads(bool english, int count)
        {
            string[] lines = Lines(english, count);
            int length = english ? GramIndex.EnglishLength : GramIndex.OtherLength;
            var expected = new Dictionary<string, List<int>>();
            for (int id = 0; id < lines.Length; id++)
                foreach (string run in Enumerable.Range(0, Math.Max(0, lines[id].Length - length + 1)).Select(i => lines[id].Substring(i, length)).Distinct())
                    (expected.TryGetValue(run, out var ids) ? ids : expected[run] = []).Add(id);

            foreach (int threads in new[] { 1, 7 })
            {
                var index = new GramIndex(new LineLetters(lines, english, threads), threads);
                foreach (var (run, ids) in expected)
                    CollectionAssert.AreEqual(ids, index.LinesAt(index.PlaceOf(run)).ToArray(), $"{run}, {threads} threads");
                Assert.AreEqual(-1, index.PlaceOf("zq".PadRight(length, 'z')));
            }
        }

        [TestMethod]
        public void EveryVariantOfALinesStart_NamesTheLine_InOrder_WhateverTheThreads()
        {
            string[] lines = Lines(english: true);
            var letters = new LineLetters(lines, english: true, threads: 7);
            var alone = new SymSpellIndex(letters);
            var shared = new SymSpellIndex(letters, threads: 7);
            var hashes = new ulong[32];
            for (int id = 0; id < lines.Length; id += 13)
                foreach (ulong hash in hashes[..SymSpellIndex.Variants(lines[id], hashes)])
                {
                    int[] found = alone.LinesOf(hash).ToArray();
                    CollectionAssert.Contains(found, id);
                    CollectionAssert.AreEqual(found.Distinct().Order().ToArray(), found);
                    CollectionAssert.AreEqual(found, shared.LinesOf(hash).ToArray());
                }
        }

        // Both keys are the same letters, so the reader cannot tell them apart: the first line of the pack wins, always.
        [TestMethod]
        public void OfTwoLinesThatReadTheSame_TheFirstOneWins_WhateverTheThreads()
        {
            foreach (string first in new[] { "Let's go!", "Let's go." })
            {
                var pack = new Dictionary<string, string> { [first] = "pierwsza" };
                foreach (string line in Lines(english: true)) pack.TryAdd(line, "inna");
                pack[first == "Let's go!" ? "Let's go." : "Let's go!"] = "druga";
                foreach (int threads in new[] { 1, 7 })
                {
                    Assert.AreEqual("pierwsza", new OptimizedMatcher(pack, "EN", threads: threads).FindClosestMatch("Lets go", out string key), $"{threads} threads");
                    Assert.AreEqual(first, key);
                }
            }
        }

        [TestMethod]
        public void Variants_LeaveOutUpToTwoLetters_EachOnce()
        {
            var hashes = new ulong[32];
            Assert.AreEqual(1 + 7 + 21, SymSpellIndex.Variants("abcdefghij", hashes), "only the first seven letters");
            Assert.AreEqual(1 + 3 + 3, SymSpellIndex.Variants("abc", hashes));
            Assert.AreEqual(3, SymSpellIndex.Variants("aaaa", hashes), "aaaa, aaa and aa");
            Assert.AreEqual(2, SymSpellIndex.Variants("a", hashes), "a, and nothing");
            Assert.AreEqual(0, SymSpellIndex.Variants("", hashes));
        }
    }
}
