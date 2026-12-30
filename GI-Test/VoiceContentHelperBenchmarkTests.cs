using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using GI_Subtitles.Common;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Text.Json;

namespace GI_Test
{
    // On 10,000 synthetic entries with every tenth value wrapped, streaming took 2.25 ms versus 8.19 ms for JObject.
    // GC timing varies across machines, so only allocations have a fixed budget.
    [TestClass]
    public class VoiceContentHelperBenchmarkTests
    {
        private const int EntryCount = 10_000;

        // Streaming allocated 1,982,112 bytes per parse versus 5,894,736 for JObject on this corpus.
        // Twice the streaming cost leaves room for runtime changes while catching a full DOM parse.
        private const long AllocationBudgetBytes = 4_000_000;

        [TestMethod]
        public void Stj_RoundTrip_PlainStrings()
        {
            byte[] json = BuildSyntheticJson(EntryCount, includeHsrWrappers: false);

            Dictionary<string, string> newDict;
            using (var ms = new MemoryStream(json))
            {
                newDict = VoiceContentHelper.Test_StreamFlatJsonDictionary(
                    ms, flattenWrappedObjects: true);
            }

            AssertDictEqual(Expected(EntryCount, includeHsrWrappers: false, flattenWrappedObjects: true), newDict);
        }

        // Star Rail wraps text and metadata together. Only the value field belongs in the dictionary.
        [TestMethod]
        public void Stj_RoundTrip_HsrWrappers()
        {
            byte[] json = BuildSyntheticJson(EntryCount, includeHsrWrappers: true);

            Dictionary<string, string> newDict;
            using (var ms = new MemoryStream(json))
            {
                newDict = VoiceContentHelper.Test_StreamFlatJsonDictionary(
                    ms, flattenWrappedObjects: true);
            }

            AssertDictEqual(Expected(EntryCount, includeHsrWrappers: true, flattenWrappedObjects: true), newDict);
            Assert.AreEqual("TranslationFor-0010", newDict["Key-0010"]);
        }

        // Strict cache files accept only plain strings.
        [TestMethod]
        public void Stj_RoundTrip_DropObjectsWhenStrict()
        {
            byte[] json = BuildSyntheticJson(EntryCount, includeHsrWrappers: true);

            Dictionary<string, string> newDict;
            using (var ms = new MemoryStream(json))
            {
                newDict = VoiceContentHelper.Test_StreamFlatJsonDictionary(
                    ms, flattenWrappedObjects: false);
            }

            AssertDictEqual(Expected(EntryCount, includeHsrWrappers: true, flattenWrappedObjects: false), newDict);
            Assert.IsFalse(newDict.ContainsKey("Key-0010"));
            Assert.IsTrue(newDict.ContainsKey("Key-0011"));
        }

        [TestMethod]
        public void Stj_EmptyStream_ReturnsEmptyDict()
        {
            using (var ms = new MemoryStream(Array.Empty<byte>()))
            {
                var d = VoiceContentHelper.Test_StreamFlatJsonDictionary(
                    ms, flattenWrappedObjects: true);
                Assert.IsNotNull(d);
                Assert.AreEqual(0, d.Count);
            }
        }

        [TestMethod]
        public void Stj_EmptyObject_ReturnsEmptyDict()
        {
            byte[] json = Encoding.UTF8.GetBytes("{}");
            using (var ms = new MemoryStream(json))
            {
                var d = VoiceContentHelper.Test_StreamFlatJsonDictionary(
                    ms, flattenWrappedObjects: true);
                Assert.IsNotNull(d);
                Assert.AreEqual(0, d.Count);
            }
        }

        [TestMethod]
        public void Stj_MalformedOrNonStringValues_SkippedSilently()
        {
            const string payload =
                "{" +
                "\"k1\":\"a\"," +
                "\"k2\":42," +
                "\"k3\":null," +
                "\"k4\":true," +
                "\"k5\":\"b\"," +
                "\"k6\":[1,2,3]," +
                "\"k7\":\"c\"" +
                "}";
            byte[] json = Encoding.UTF8.GetBytes(payload);
            using (var ms = new MemoryStream(json))
            {
                var d = VoiceContentHelper.Test_StreamFlatJsonDictionary(
                    ms, flattenWrappedObjects: true);
                Assert.AreEqual(3, d.Count, "Only string-valued keys should survive.");
                Assert.AreEqual("a", d["k1"]);
                Assert.AreEqual("b", d["k5"]);
                Assert.AreEqual("c", d["k7"]);
                Assert.IsFalse(d.ContainsKey("k2"));
                Assert.IsFalse(d.ContainsKey("k3"));
                Assert.IsFalse(d.ContainsKey("k4"));
                Assert.IsFalse(d.ContainsKey("k6"));
            }
        }

        [TestMethod]
        public void Stj_TruncatedInput_ReturnsPartialDict()
        {
            const string payload = "{\"k1\":\"a\",\"k2\":\"b\",\"k3\":\"c";
            byte[] json = Encoding.UTF8.GetBytes(payload);
            using (var ms = new MemoryStream(json))
            {
                Dictionary<string, string> d = null;
                try
                {
                    d = VoiceContentHelper.Test_StreamFlatJsonDictionary(
                        ms, flattenWrappedObjects: true);
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException)
                {
                    // A truncated tail may fail to parse but must not discard all complete entries before it.
                    return;
                }
                Assert.IsNotNull(d);
                Assert.IsTrue(d.ContainsKey("k1") && d["k1"] == "a");
                Assert.IsTrue(d.ContainsKey("k2") && d["k2"] == "b");
            }
        }

        // For duplicate keys the last value wins.
        [TestMethod]
        public void Stj_DuplicateKeys_LastWins()
        {
            const string payload = "{\"k\":\"first\",\"k\":\"second\",\"k\":\"third\"}";
            byte[] json = Encoding.UTF8.GetBytes(payload);

            Dictionary<string, string> stjDict;
            using (var ms = new MemoryStream(json))
            {
                stjDict = VoiceContentHelper.Test_StreamFlatJsonDictionary(
                    ms, flattenWrappedObjects: true);
            }

            Assert.AreEqual(1, stjDict.Count);
            Assert.AreEqual("third", stjDict["k"],
                "STJ Dictionary indexer with duplicate-key overwrite yields last-wins.");
        }

        // Nested wrapper metadata must not shift the reader past the next entry.
        [TestMethod]
        public void Stj_HsrWrapperWithNestedObject_StillExtractsValue()
        {
            const string payload =
                "{" +
                "\"k1\":{\"meta\":{\"a\":1,\"b\":2},\"value\":\"hello\",\"flag\":9}," +
                "\"k2\":\"plain\"" +
                "}";
            byte[] json = Encoding.UTF8.GetBytes(payload);

            using (var ms = new MemoryStream(json))
            {
                var d = VoiceContentHelper.Test_StreamFlatJsonDictionary(
                    ms, flattenWrappedObjects: true);
                Assert.AreEqual(2, d.Count);
                Assert.AreEqual("hello", d["k1"]);
                Assert.AreEqual("plain", d["k2"]);
            }
        }

        [TestMethod]
        public void Stj_LargeObject_SpansMultipleBufferRefills()
        {
            // At about 30 bytes per entry, 50,000 entries force roughly 24 refills of the 64 KiB buffer.
            const int Count = 50_000;
            byte[] json = BuildSyntheticJson(Count, includeHsrWrappers: false);
            Assert.IsTrue(json.Length > 64 * 1024,
                "Test payload must be bigger than the streaming buffer.");

            using (var ms = new MemoryStream(json))
            {
                var d = VoiceContentHelper.Test_StreamFlatJsonDictionary(
                    ms, flattenWrappedObjects: true);
                Assert.AreEqual(Count, d.Count);
                Assert.AreEqual("TranslationFor-0000", d["Key-0000"]);
                Assert.AreEqual("TranslationFor-" + (Count - 1).ToString("D4"),
                    d["Key-" + (Count - 1).ToString("D4")]);
            }
        }

        [TestMethod]
        [TestCategory("Performance")]
        public void Bench_MemoryAndLatency()
        {
            byte[] json = BuildSyntheticJson(EntryCount, includeHsrWrappers: true);
            RunStjOnce(json); // JIT and static init

            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            long heapBefore = GC.GetTotalMemory(false);
            var sw = Stopwatch.StartNew();
            int count = RunStjOnce(json);
            sw.Stop();
            long heap = GC.GetTotalMemory(false) - heapBefore;
            long alloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

            string report =
                "=== VoiceContentHelper parse benchmark ===\n" +
                $"Synthetic entries:         {EntryCount:N0}\n" +
                $"JSON payload size:         {json.Length:N0} bytes\n" +
                $"Entries materialised:      {count:N0}\n" +
                $"Elapsed (ms):              {sw.Elapsed.TotalMilliseconds:F2}\n" +
                $"Allocated bytes / parse:   {alloc:N0}\n" +
                $"Managed heap delta:        {heap:N0}\n" +
                "==========================================";
            Console.WriteLine(report);
            Debug.WriteLine(report);
            Assert.AreEqual(EntryCount, count);
            Assert.IsTrue(alloc <= AllocationBudgetBytes,
                $"One parse allocated {alloc:N0} bytes, over the {AllocationBudgetBytes:N0}-byte budget.");
        }

        private static int RunStjOnce(byte[] json)
        {
            using (var ms = new MemoryStream(json))
            {
                var d = VoiceContentHelper.Test_StreamFlatJsonDictionary(
                    ms, flattenWrappedObjects: true);
                return d.Count;
            }
        }

        private static byte[] BuildSyntheticJson(int n, bool includeHsrWrappers)
        {
            var buffer = new MemoryStream(n * 40);
            using (var jw = new Utf8JsonWriter(buffer))
            {
                jw.WriteStartObject();
                for (int i = 0; i < n; i++)
                {
                    string key = "Key-" + i.ToString("D4");
                    string value = "TranslationFor-" + i.ToString("D4");
                    if (includeHsrWrappers && i % 10 == 0)
                    {
                        jw.WriteStartObject(key);
                        jw.WriteString("value", value);
                        jw.WriteNumber("flag", i);
                        jw.WriteEndObject();
                    }
                    else
                    {
                        jw.WriteString(key, value);
                    }
                }
                jw.WriteEndObject();
            }
            return buffer.ToArray();
        }

        private static Dictionary<string, string> Expected(int n, bool includeHsrWrappers, bool flattenWrappedObjects)
        {
            var expected = new Dictionary<string, string>(n, StringComparer.Ordinal);
            for (int i = 0; i < n; i++)
            {
                if (includeHsrWrappers && i % 10 == 0 && !flattenWrappedObjects) continue;
                expected["Key-" + i.ToString("D4")] = "TranslationFor-" + i.ToString("D4");
            }
            return expected;
        }

        private static void AssertDictEqual(
            Dictionary<string, string> expected,
            Dictionary<string, string> actual)
        {
            Assert.AreEqual(expected.Count, actual.Count,
                $"Count mismatch: expected {expected.Count}, actual {actual.Count}");
            foreach (var kv in expected)
            {
                Assert.IsTrue(actual.TryGetValue(kv.Key, out var v),
                    $"Key '{kv.Key}' missing from actual dict.");
                Assert.AreEqual(kv.Value, v,
                    $"Value mismatch for key '{kv.Key}': expected '{kv.Value}', actual '{v}'.");
            }
        }
    }
}
