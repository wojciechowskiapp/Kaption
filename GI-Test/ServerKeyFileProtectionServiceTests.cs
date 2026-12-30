// Deterministic activation data and the production machine fingerprint exercise the server-key file format.
// Unsupported v1 cache files must be downloaded again.

using System;
using System.IO;
using System.Security.Cryptography;
using GI_Subtitles.Services.Security;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class ServerKeyFileProtectionServiceTests
    {
        private string _scratchDir;

        [TestInitialize]
        public void SetUp()
        {
            _scratchDir = Path.Combine(
                Path.GetTempPath(),
                "kaption-skp-tests-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_scratchDir);
        }

        [TestCleanup]
        public void TearDown()
        {
            try { if (Directory.Exists(_scratchDir)) Directory.Delete(_scratchDir, recursive: true); }
            catch { }
        }

        private static ActivationData FakeActivation(byte[] secret = null, int iterations = 100_000)
        {
            byte[] s = secret ?? new byte[32];
            if (secret == null)
            {
                // Deterministic per-test key so a failure is reproducible.
                for (int i = 0; i < s.Length; i++) s[i] = (byte)(i * 11 + 7);
            }
            return new ActivationData
            {
                UserId = "test-user",
                Email = "test@example.invalid",
                ActivationId = "test-activation",
                DeviceSessionJwt = "fake-jwt",
                ExpiresAtUnix = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds(),
                StoredAtUtc = DateTime.UtcNow,
                DeviceFileProtectionSecret = s,
                DeviceFileProtectionIssuedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                DeviceFileProtectionExpiresAtUnixMs =
                    DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeMilliseconds(),
                DeviceFileProtectionSchemeVersion = 1,
                DeviceFileProtectionPbkdf2Iterations = iterations,
            };
        }

        [TestMethod]
        [TestCategory("Security")]
        public void RoundTrip_V2_Succeeds()
        {
            var activation = FakeActivation();
            var svc = new ServerKeyFileProtectionService(() => activation);

            byte[] plaintext = new byte[257 * 1024 + 7]; // several read buffers and a tail
            new Random(1234).NextBytes(plaintext);

            string path = Path.Combine(_scratchDir, "TestPack.gisub");
            svc.EncryptBytes(plaintext, path);

            Assert.IsTrue(File.Exists(path), "encrypted output written");
            Assert.AreEqual(
                ProtectedFileFormat.HeaderVersion2ServerKey,
                ProtectedFileFormat.PeekFormatVersion(path),
                "header version should be v2 (server-key)");

            using (var ms = svc.DecryptToStream(path))
            {
                byte[] decrypted = ms.ToArray();
                CollectionAssert.AreEqual(plaintext, decrypted, "round-trip plaintext mismatch");
            }
            using (var stream = svc.OpenDecryptStream(path))
            {
                var read = new MemoryStream();
                stream.CopyTo(read);
                CollectionAssert.AreEqual(plaintext, read.ToArray());
            }
        }

        [TestMethod]
        [TestCategory("Security")]
        public void TamperedCiphertext_FailsHmac()
        {
            var activation = FakeActivation();
            var svc = new ServerKeyFileProtectionService(() => activation);

            byte[] plaintext = new byte[512];
            new Random(7).NextBytes(plaintext);

            string path = Path.Combine(_scratchDir, "Tampered.gisub");
            svc.EncryptBytes(plaintext, path);

            // Flip a single byte well inside the ciphertext (past the 54-byte header).
            byte[] data = File.ReadAllBytes(path);
            int target = ProtectedFileFormat.PayloadOffset + 4;
            data[target] ^= 0x01;
            File.WriteAllBytes(path, data);

            // Authenticate before releasing any plaintext.
            Assert.Throws<CryptographicException>(() => svc.DecryptToStream(path));
            Assert.Throws<CryptographicException>(() => svc.OpenDecryptStream(path));
        }

        [TestMethod]
        [TestCategory("Security")]
        public void NoActivationSecret_ThrowsInvalidOperation()
        {
            // Missing provisioning must fail explicitly to prevent corrupt cache writes.
            var activation = new ActivationData
            {
                UserId = "test-user",
                Email = "test@example.invalid",
                DeviceSessionJwt = "fake",
                ExpiresAtUnix = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds(),
                StoredAtUtc = DateTime.UtcNow,
            };
            var svc = new ServerKeyFileProtectionService(() => activation);

            string path = Path.Combine(_scratchDir, "Unprovisioned.gisub");
            try
            {
                svc.EncryptBytes(new byte[16], path);
                Assert.Fail("Expected InvalidOperationException when activation has no file-protection secret");
            }
            catch (InvalidOperationException)
            {
            }
        }

        [TestMethod]
        [TestCategory("Security")]
        public void StreamingEncrypt_RoundTrip_Succeeds()
        {
            var activation = FakeActivation();
            var svc = new ServerKeyFileProtectionService(() => activation);

            byte[] plaintext = new byte[64 * 1024 + 137]; // crosses block + odd tail
            new Random(2025).NextBytes(plaintext);

            string path = Path.Combine(_scratchDir, "Streamed.gisub");
            using (var sink = svc.OpenEncryptStream(path))
            {
                sink.Write(plaintext, 0, plaintext.Length);
                sink.Complete();
            }

            Assert.IsTrue(File.Exists(path));
            Assert.AreEqual(
                ProtectedFileFormat.HeaderVersion2ServerKey,
                ProtectedFileFormat.PeekFormatVersion(path));
            Assert.IsFalse(File.Exists(path + ".tmp"), "tmp should have been renamed away");

            using (var ms = svc.DecryptToStream(path))
            {
                CollectionAssert.AreEqual(plaintext, ms.ToArray());
            }
        }

        [TestMethod]
        [TestCategory("Security")]
        public void StreamingEncrypt_AbortPath_ReapsTmp()
        {
            // Disposal without Complete must remove the temporary file so exceptions cannot publish partial packs.
            var activation = FakeActivation();
            var svc = new ServerKeyFileProtectionService(() => activation);

            string path = Path.Combine(_scratchDir, "Aborted.gisub");
            using (var sink = svc.OpenEncryptStream(path))
            {
                sink.Write(new byte[1024], 0, 1024);
            }

            Assert.IsFalse(File.Exists(path), "no final file should be produced on abort");
            Assert.IsFalse(File.Exists(path + ".tmp"), "tmp should be reaped on abort");
        }

    }
}
