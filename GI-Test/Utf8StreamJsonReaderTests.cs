using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using GI_Subtitles.Common;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // A parse failure in the 18 MB dialogue graph silently disables chain prediction.
    [TestClass]
    public class Utf8StreamJsonReaderTests
    {
        private static Stream Utf8(string json, bool withBom = false)
        {
            var ms = new MemoryStream();
            if (withBom)
            {
                byte[] bom = Encoding.UTF8.GetPreamble();
                ms.Write(bom, 0, bom.Length);
            }
            byte[] body = Encoding.UTF8.GetBytes(json);
            ms.Write(body, 0, body.Length);
            ms.Position = 0;
            return ms;
        }

        // Short reads force tokens across buffer boundaries.
        private sealed class ChokedStream : Stream
        {
            private readonly Stream _inner;
            private readonly int _chunk;
            public ChokedStream(Stream inner, int chunk) { _inner = inner; _chunk = chunk; }
            public override int Read(byte[] buffer, int offset, int count) =>
                _inner.Read(buffer, offset, Math.Min(count, _chunk));
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;
            public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long o, SeekOrigin r) => throw new NotSupportedException();
            public override void SetLength(long v) => throw new NotSupportedException();
            public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
        }

        private static List<string> ReadPropertyNames(Stream s)
        {
            var names = new List<string>();
            using (var r = new Utf8StreamJsonReader(s))
            {
                while (r.Read())
                {
                    if (r.TokenType == JsonTokenType.PropertyName)
                        names.Add(r.GetString());
                }
            }
            return names;
        }

        [TestMethod]
        public void SkipsUtf8Bom()
        {
            // SaveCompactJson writes a UTF-8 BOM (EF BB BF) which Utf8JsonReader rejects.
            var names = ReadPropertyNames(Utf8("{\"a\":1,\"b\":2}", withBom: true));
            CollectionAssert.AreEqual(new[] { "a", "b" }, names);
        }

        [TestMethod]
        public void ParsesWithoutBom()
        {
            var names = ReadPropertyNames(Utf8("{\"a\":1,\"b\":2}"));
            CollectionAssert.AreEqual(new[] { "a", "b" }, names);
        }

        [TestMethod]
        public void SkipsBomWhenItSpansABufferRefill()
        {
            var names = ReadPropertyNames(
                new ChokedStream(Utf8("{\"a\":1}", withBom: true), 1));
            CollectionAssert.AreEqual(new[] { "a" }, names);
        }

        [TestMethod]
        public void QuotedHashAboveInt64MaxRoundTripsExactly()
        {
            // About half of Star Rail's xxHash64 values exceed long.MaxValue.
            // Builders quote them to preserve the full range.
            const ulong expected = 13056811057485265789UL;
            using (var r = new Utf8StreamJsonReader(Utf8("{\"h\":\"13056811057485265789\"}")))
            {
                Assert.IsTrue(r.Read());
                Assert.IsTrue(r.Read());
                Assert.IsTrue(r.Read());
                Assert.AreEqual(expected, r.GetUInt64());
            }
        }

        [TestMethod]
        public void UnquotedUInt64MaxRoundTripsExactly()
        {
            using (var r = new Utf8StreamJsonReader(Utf8("{\"h\":18446744073709551615}")))
            {
                Assert.IsTrue(r.Read());
                Assert.IsTrue(r.Read());
                Assert.IsTrue(r.Read());
                Assert.AreEqual(ulong.MaxValue, r.GetUInt64());
            }
        }

        [TestMethod]
        public void NumericValueReadsAsStringLikeTheOldReader()
        {
            // Callers expect RoleId as text even when the source JSON uses a number.
            using (var r = new Utf8StreamJsonReader(Utf8("{\"ri\":1005}")))
            {
                Assert.IsTrue(r.Read());
                Assert.IsTrue(r.Read());
                Assert.IsTrue(r.Read());
                Assert.AreEqual("1005", r.GetString());
            }
        }

        [TestMethod]
        public void SkipTraversesSubtreeLargerThanTheBuffer()
        {
            var sb = new StringBuilder("{\"skipme\":[");
            for (int i = 0; i < 40000; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(i);
            }
            sb.Append("],\"after\":7}");

            using (var r = new Utf8StreamJsonReader(Utf8(sb.ToString())))
            {
                Assert.IsTrue(r.Read());
                Assert.IsTrue(r.Read());
                Assert.AreEqual("skipme", r.GetString());
                r.Read();
                r.Skip();
                Assert.IsTrue(r.Read());
                Assert.AreEqual("after", r.GetString());
            }
        }

        [TestMethod]
        [DataRow(1)]
        [DataRow(7)]
        [DataRow(64)]
        [DataRow(65536)]
        public void ProducesIdenticalTokensRegardlessOfChunkSize(int chunk)
        {
            const string json = "{\"1\":{\"h\":\"18446744073709551615\",\"n\":[1,2,3],\"rt\":\"NPC\"}," +
                                "\"2\":{\"h\":42,\"rt\":\"PLAYER\",\"pl\":\"Zażółć gęślą jaźń\"}}";
            var expected = ReadPropertyNames(Utf8(json));
            var actual = ReadPropertyNames(new ChokedStream(Utf8(json), chunk));
            CollectionAssert.AreEqual(expected, actual, $"chunk size {chunk} changed the token stream");
        }

        /// <summary>Otherwise a damaged file passes for a whole one and replaces the player's working subtitles.</summary>
        [TestMethod]
        public void TextThatIsNotUtf8_IsRefused_EvenWhenNobodyAsksForIt()
        {
            byte[] json = Encoding.UTF8.GetBytes("{\"1\":\"ab\"}");
            json[6] = 0xFF;
            using var r = new Utf8StreamJsonReader(new MemoryStream(json));
            Assert.IsTrue(r.Read());
            Assert.IsTrue(r.Read());
            Assert.ThrowsExactly<InvalidOperationException>(() => r.Read());
        }

        [TestMethod]
        public void PreservesNonAsciiValues()
        {
            using (var r = new Utf8StreamJsonReader(Utf8("{\"pl\":\"Zażółć gęślą jaźń\"}")))
            {
                Assert.IsTrue(r.Read());
                Assert.IsTrue(r.Read());
                Assert.IsTrue(r.Read());
                Assert.AreEqual("Zażółć gęślą jaźń", r.GetString());
            }
        }
    }
}
