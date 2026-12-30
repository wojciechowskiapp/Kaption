// Streaming must preserve the .gisub file format.
// Disposing without Complete must discard unfinished output.

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using GI_Subtitles.Services.Security;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class DictionarySyncStreamingTests
    {
        // A 10 MB payload makes full plaintext and ciphertext copies cost about 20 MB on the large object heap.
        private const int PayloadBytes = 10 * 1024 * 1024;

        private string _tmpDir;

        [TestInitialize]
        public void Setup()
        {
            _tmpDir = Path.Combine(Path.GetTempPath(), "kaption-stream-tests-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_tmpDir);
        }

        [TestCleanup]
        public void Teardown()
        {
            try { if (Directory.Exists(_tmpDir)) Directory.Delete(_tmpDir, recursive: true); }
            catch { }
        }

        [TestMethod]
        public void StreamingEncrypt_RoundTrips_10MBPayload()
        {
            // A fixed seed makes the synthetic plaintext reproducible.
            byte[] plaintext = MakeDeterministicPayload(PayloadBytes, seed: 0xBEEF);
            string plainPath = Path.Combine(_tmpDir, "plain.bin");
            File.WriteAllBytes(plainPath, plaintext);

            string encryptedPath = Path.Combine(_tmpDir, "out.gisub");
            var service = TestProtection.Create();

            service.EncryptFileStreaming(plainPath, encryptedPath);

            Assert.IsTrue(File.Exists(encryptedPath), "output .gisub missing");
            Assert.IsFalse(File.Exists(encryptedPath + ".tmp"), ".tmp should have been atomically renamed");
            Assert.IsTrue(new FileInfo(encryptedPath).Length > plaintext.Length,
                "ciphertext must be at least as big as plaintext (header + AES padding)");

            // A second pooled copy can retain a full payload after startup.
            long before = GC.GetAllocatedBytesForCurrentThread();
            using (var decrypted = service.DecryptToStream(encryptedPath))
            {
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.IsTrue(allocated < PayloadBytes * 3L / 2, $"reading a {PayloadBytes:N0} byte pack took {allocated:N0} bytes");

                byte[] roundTrip = decrypted.ToArray();
                Assert.AreEqual(plaintext.Length, roundTrip.Length, "decrypted length differs");
                Assert.IsTrue(ByteArraysEqual(plaintext, roundTrip),
                    "decrypted bytes do not match original plaintext");
            }
        }

        // This exception triggers pack repair before players see garbled lines.
        [TestMethod]
        public void DecryptToStream_RefusesAChangedACutAndAForeignPack()
        {
            string path = Path.Combine(_tmpDir, "TextMapPL.gisub");
            TestProtection.Create().EncryptBytes(MakeDeterministicPayload(4096, seed: 0x51), path);
            byte[] whole = File.ReadAllBytes(path);

            byte[] changed = (byte[])whole.Clone();
            changed[^1] ^= 1;
            // Cut on a cipher block, where only the integrity check can tell.
            foreach (byte[] broken in new[] { changed, whole[..^16], whole[..ProtectedFileFormat.HeaderSize] })
            {
                File.WriteAllBytes(path, broken);
                Assert.ThrowsExactly<CryptographicException>(() => TestProtection.Create().DecryptToStream(path));
            }

            File.WriteAllBytes(path, whole);
            Assert.ThrowsExactly<CryptographicException>(() => TestProtection.Create(seed: 7).DecryptToStream(path));
        }

        [TestMethod]
        public void StreamingEncrypt_MatchesLegacyFormat()
        {
            byte[] plaintext = Encoding.UTF8.GetBytes("Hello Kaption — streaming test.");
            string plainPath = Path.Combine(_tmpDir, "small.bin");
            File.WriteAllBytes(plainPath, plaintext);

            var service = TestProtection.Create();

            string legacyPath = Path.Combine(_tmpDir, "legacy.gisub");
            string streamingPath = Path.Combine(_tmpDir, "streaming.gisub");

            service.EncryptFile(plainPath, legacyPath);
            service.EncryptFileStreaming(plainPath, streamingPath);

            // Each file uses a random IV, so compare decrypted contents.
            using (var a = service.DecryptToStream(legacyPath))
            using (var b = service.DecryptToStream(streamingPath))
            {
                byte[] aBytes = a.ToArray();
                byte[] bBytes = b.ToArray();
                Assert.IsTrue(ByteArraysEqual(aBytes, bBytes), "legacy and streaming decrypts differ");
                Assert.IsTrue(ByteArraysEqual(plaintext, aBytes), "legacy decrypt differs from source");
            }
        }

        [TestMethod]
        [TestCategory("Performance")]
        public void StreamingEncrypt_AllocatesFarLessThanPayload()
        {
            // Thread allocations are cumulative and do not measure peak working set.

            byte[] plaintext = MakeDeterministicPayload(PayloadBytes, seed: 0x1234);
            string plainPath = Path.Combine(_tmpDir, "big.bin");
            File.WriteAllBytes(plainPath, plaintext);

            string encryptedPath = Path.Combine(_tmpDir, "big.gisub");
            var service = TestProtection.Create();

            // Exclude the one-time PBKDF2 key derivation from the streaming budget.
            string warmupEncrypted = Path.Combine(_tmpDir, "warmup.gisub");
            service.EncryptBytes(new byte[] { 1, 2, 3 }, warmupEncrypted);

            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);

            long before = GC.GetAllocatedBytesForCurrentThread();
            service.EncryptFileStreaming(plainPath, encryptedPath);
            long after = GC.GetAllocatedBytesForCurrentThread();

            long allocated = after - before;

            // The 30 MB budget allows CryptoStream scratch buffers.
            // On .NET Framework 4.8 those buffers totaled about 10 MB for 10 MB of input.
            long budget = 30 * 1024 * 1024;
            Assert.IsTrue(allocated < budget,
                $"streaming encrypt allocated {allocated:N0} bytes for a {PayloadBytes:N0} byte payload — expected < {budget:N0}");
        }

        [TestMethod]
        public void OpenEncryptStream_CleansUpTempOnWriterException()
        {
            // Disposal must remove the temporary file if the producer fails mid-write.
            string encryptedPath = Path.Combine(_tmpDir, "failed.gisub");
            var service = TestProtection.Create();

            try
            {
                using (var sink = service.OpenEncryptStream(encryptedPath))
                {
                    sink.Write(new byte[] { 1, 2, 3, 4, 5 }, 0, 5);
                    throw new InvalidOperationException("simulated producer failure");
                }
            }
            catch (InvalidOperationException)
            {
            }

            Assert.IsFalse(File.Exists(encryptedPath), "final .gisub should not exist after aborted write");
            Assert.IsFalse(File.Exists(encryptedPath + ".tmp"), ".tmp should not linger after aborted write");
        }

        [TestMethod]
        public void DistributionCipher_StreamingDecrypt_RoundTrips()
        {
            // The synthetic blob follows the backend's .gisub-dist layout.
            byte[] distKey = RandomBytes(32);
            byte[] plaintext = MakeDeterministicPayload(2 * 1024 * 1024, seed: 0xF00D);

            string distPath = Path.Combine(_tmpDir, "pack.gisub-dist");
            WriteDistBlob(distPath, plaintext, distKey);

            DistributionCipher.DecryptFileInPlaceStreaming(distPath, distKey);

            byte[] actual = File.ReadAllBytes(distPath);
            Assert.AreEqual(plaintext.Length, actual.Length, "decrypted length differs");
            Assert.IsTrue(ByteArraysEqual(plaintext, actual), "decrypted bytes do not match source");
        }

        [TestMethod]
        public void DistributionCipher_StreamingDecrypt_DetectsTampering()
        {
            // Authenticate ciphertext before decryption so a compromised download cannot feed invalid data to the app.
            byte[] distKey = RandomBytes(32);
            byte[] plaintext = Encoding.UTF8.GetBytes("PL translations body — do not tamper");

            string distPath = Path.Combine(_tmpDir, "tampered.gisub-dist");
            WriteDistBlob(distPath, plaintext, distKey);

            byte[] blob = File.ReadAllBytes(distPath);
            blob[blob.Length - 1] ^= 0x01;
            File.WriteAllBytes(distPath, blob);

            try
            {
                DistributionCipher.DecryptFileInPlaceStreaming(distPath, distKey);
                Assert.Fail("expected CryptographicException on HMAC mismatch");
            }
            catch (CryptographicException)
            {
            }

            Assert.IsFalse(File.Exists(distPath + ".decrypted.tmp"),
                "temp file must be cleaned up on tamper detection");
        }

        [TestMethod]
        public void DistributionCipher_StreamingDecrypt_RejectsWrongKey()
        {
            // A different account or key rotation can invalidate the session key.
            byte[] realKey = RandomBytes(32);
            byte[] wrongKey = RandomBytes(32);
            byte[] plaintext = Encoding.UTF8.GetBytes("valid payload, wrong key will fail");

            string distPath = Path.Combine(_tmpDir, "wrong-key.gisub-dist");
            WriteDistBlob(distPath, plaintext, realKey);

            try
            {
                DistributionCipher.DecryptFileInPlaceStreaming(distPath, wrongKey);
                Assert.Fail("expected CryptographicException when key doesn't match");
            }
            catch (CryptographicException)
            {
            }

            Assert.IsFalse(File.Exists(distPath + ".decrypted.tmp"),
                "temp file must not linger when the key is wrong");

            // Preserve ciphertext on authentication failure so a refreshed key can retry without another download.
            Assert.IsTrue(File.Exists(distPath),
                "source .gisub-dist must not be deleted on HMAC failure");
        }

        [TestMethod]
        public void DistributionCipher_StreamingDecrypt_TruncatedBlobThrows()
        {
            // Reject truncated headers before allocating AES state.
            string distPath = Path.Combine(_tmpDir, "truncated.gisub-dist");
            File.WriteAllBytes(distPath, new byte[] { 0x4B, 0x41, 0x50, 0x44, 0x01 }); // KAPD + version, nothing else

            byte[] distKey = RandomBytes(32);
            try
            {
                DistributionCipher.DecryptFileInPlaceStreaming(distPath, distKey);
                Assert.Fail("expected CryptographicException on truncated blob");
            }
            catch (CryptographicException)
            {
            }

            Assert.IsFalse(File.Exists(distPath + ".decrypted.tmp"),
                "temp file must not linger on truncated input");
        }

        [TestMethod]
        public void OpenEncryptStream_CancellationFromThrowingSource_CleansUpTemp()
        {
            // Cancellation during CopyTo must leave neither a temporary file nor a published pack.
            string encryptedPath = Path.Combine(_tmpDir, "cancelled.gisub");
            var service = TestProtection.Create();

            var source = new ThrowingStream(
                throwAfterBytes: 4096,
                exceptionToThrow: new OperationCanceledException("simulated CT cancellation"));

            try
            {
                using (var sink = service.OpenEncryptStream(encryptedPath))
                {
                    source.CopyTo(sink, 16 * 1024);
                    sink.Complete();
                }
            }
            catch (OperationCanceledException)
            {
            }

            Assert.IsFalse(File.Exists(encryptedPath),
                "final .gisub must not exist after cancellation");
            Assert.IsFalse(File.Exists(encryptedPath + ".tmp"),
                ".tmp must be cleaned up after cancellation");
        }

        [TestMethod]
        [TestCategory("Performance")]
        public void DistributionCipher_StreamingDecrypt_AllocatesFarLessThanPayload()
        {
            byte[] distKey = RandomBytes(32);
            byte[] plaintext = MakeDeterministicPayload(PayloadBytes, seed: 0xCAFE);

            string distPath = Path.Combine(_tmpDir, "budget.gisub-dist");
            WriteDistBlob(distPath, plaintext, distKey);

            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);

            long before = GC.GetAllocatedBytesForCurrentThread();
            DistributionCipher.DecryptFileInPlaceStreaming(distPath, distKey);
            long after = GC.GetAllocatedBytesForCurrentThread();

            long allocated = after - before;
            // The same 30 MB budget covers both authentication and decryption passes.
            long budget = 30 * 1024 * 1024;
            Assert.IsTrue(allocated < budget,
                $"streaming distribution decrypt allocated {allocated:N0} bytes for a {PayloadBytes:N0} byte payload — expected < {budget:N0}");
        }

        private static byte[] MakeDeterministicPayload(int length, int seed)
        {
            var rand = new Random(seed);
            var buf = new byte[length];
            rand.NextBytes(buf);
            return buf;
        }

        private static byte[] RandomBytes(int count)
        {
            var buf = new byte[count];
            System.Security.Cryptography.RandomNumberGenerator.Fill(buf);
            return buf;
        }

        private static bool ByteArraysEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null) return a == b;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        // Server layout after the reserved bytes is IV, HMAC, then AES-256-CBC ciphertext with PKCS7 padding.
        private static void WriteDistBlob(string path, byte[] plaintext, byte[] distKey)
        {
            byte[] iv = RandomBytes(16);
            byte[] encKey = HmacDerive(distKey, "kaption-enc-v1");
            byte[] hmacKey = HmacDerive(distKey, "kaption-hmac-v1");

            byte[] ciphertext;
            using (var aes = Aes.Create())
            {
                aes.KeySize = 256;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = encKey;
                aes.IV = iv;
                using (var enc = aes.CreateEncryptor())
                {
                    ciphertext = enc.TransformFinalBlock(plaintext, 0, plaintext.Length);
                }
            }

            byte[] mac;
            using (var h = new HMACSHA256(hmacKey))
                mac = h.ComputeHash(ciphertext);

            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(new byte[] { 0x4B, 0x41, 0x50, 0x44 }, 0, 4);  // "KAPD"
                fs.WriteByte(1);  // version
                fs.WriteByte(0);  // reserved
                fs.Write(iv, 0, 16);
                fs.Write(mac, 0, 32);
                fs.Write(ciphertext, 0, ciphertext.Length);
            }
        }

        private static byte[] HmacDerive(byte[] distKey, string label)
        {
            using (var h = new HMACSHA256(distKey))
                return h.ComputeHash(Encoding.UTF8.GetBytes(label));
        }

        // Simulate a network interruption after CopyTo has made progress.
        private sealed class ThrowingStream : Stream
        {
            private readonly int _throwAfter;
            private readonly Exception _ex;
            private int _read;

            public ThrowingStream(int throwAfterBytes, Exception exceptionToThrow)
            {
                _throwAfter = throwAfterBytes;
                _ex = exceptionToThrow;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_read >= _throwAfter) throw _ex;
                int toGive = Math.Min(count, _throwAfter - _read);
                for (int i = 0; i < toGive; i++) buffer[offset + i] = (byte)((_read + i) & 0xFF);
                _read += toGive;
                return toGive;
            }
        }
    }
}
