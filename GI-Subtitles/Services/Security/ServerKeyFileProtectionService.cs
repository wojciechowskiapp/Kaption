using System;
using System.IO;
using System.Security.Cryptography;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Network;

namespace GI_Subtitles.Services.Security
{
    /// <summary>
    /// Bind v2 files to the server's 32-byte device secret and the local fingerprint. The secret stays under DPAPI.
    /// Startup removes unsupported v1 and v3 files so sync can replace them.
    /// </summary>
    public sealed class ServerKeyFileProtectionService : IFileProtectionService
    {
        private static readonly byte[] HmacSalt =
        {
            0x68, 0x6D, 0x61, 0x63, // "hmac"
            0x2D, 0x73, 0x61, 0x6C, // "-sal"
            0x74, 0x2D, 0x76, 0x32  // "t-v2"
        };

        private const int KeySizeBytes = 32; // AES-256
        private const int IvSizeBytes = 16;

        private readonly Func<ActivationData> _loadActivation;
        private readonly Pbkdf2Sha256 _kdf;

        // Reuse keys across the ten services created at startup.
        // Derivation can take 250 ms on a slow PC.
        private sealed record DerivedKeys(byte[] Source, int Iterations, byte[] EncryptionKey, byte[] HmacKey);
        private static volatile DerivedKeys _lastDerived;

        private readonly object _keyLock = new object();
        private byte[] _encryptionKey;
        private byte[] _hmacKey;
        private long _derivedFromIssuedAtUnixMs;   // issuance time detects secret rotation

        public ServerKeyFileProtectionService()
            : this(ActivationStore.Load)
        {
        }

        public ServerKeyFileProtectionService(Func<ActivationData> activationLoader)
            : this(activationLoader, Pbkdf2Sha256.Shared)
        {
        }

        internal ServerKeyFileProtectionService(Func<ActivationData> activationLoader, Pbkdf2Sha256 kdf)
        {
            _loadActivation = activationLoader ?? throw new ArgumentNullException(nameof(activationLoader));
            _kdf = kdf ?? throw new ArgumentNullException(nameof(kdf));
        }

        public void EncryptFile(string plaintextPath, string encryptedPath)
        {
            if (!File.Exists(plaintextPath))
                throw new FileNotFoundException("Plaintext file not found", plaintextPath);

            byte[] plaintext = File.ReadAllBytes(plaintextPath);
            EncryptBytes(plaintext, encryptedPath);
        }

        public void EncryptBytes(byte[] plaintext, string encryptedPath)
        {
            if (plaintext == null) throw new ArgumentNullException(nameof(plaintext));
            if (string.IsNullOrEmpty(encryptedPath))
                throw new ArgumentException("encryptedPath required", nameof(encryptedPath));

            EnsureKeys();

            byte[] iv = new byte[IvSizeBytes];
            RandomNumberGenerator.Fill(iv);

            byte[] ciphertext;
            using (var aes = Aes.Create())
            {
                aes.KeySize = 256;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = _encryptionKey;
                aes.IV = iv;
                using (var encryptor = aes.CreateEncryptor())
                {
                    ciphertext = encryptor.TransformFinalBlock(plaintext, 0, plaintext.Length);
                }
            }

            byte[] hmac;
            using (var sha = new HMACSHA256(_hmacKey))
            {
                hmac = sha.ComputeHash(ciphertext);
            }

            var category = DetectCategory(encryptedPath);
            string tmp = encryptedPath + ".tmp";
            try
            {
                using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                {
                    ProtectedFileFormat.WriteHeaderVersion(
                        stream, iv, hmac, category,
                        ProtectedFileFormat.HeaderVersion2ServerKey);
                    stream.Write(ciphertext, 0, ciphertext.Length);
                    stream.Flush(flushToDisk: true);
                }
                GI_Subtitles.Common.SafeFile.Replace(tmp, encryptedPath);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }

        public MemoryStream DecryptToStream(string encryptedPath)
        {
            if (!File.Exists(encryptedPath))
                throw new FileNotFoundException("Encrypted file not found", encryptedPath);

            byte version = ProtectedFileFormat.PeekFormatVersion(encryptedPath);
            if (version != ProtectedFileFormat.HeaderVersion2ServerKey)
                throw new InvalidDataException(
                    $"Unsupported .gisub version {version} — ServerKey scheme reads v2 only. "
                    + "Legacy v1 files from before the source-available migration must be deleted "
                    + "by the startup sweep in App.OnStartup so the next sync re-encrypts as v2.");

            EnsureKeys();
            byte[] data = File.ReadAllBytes(encryptedPath);
            if (data.Length < ProtectedFileFormat.HeaderSize)
                throw new InvalidDataException("File too short to be a valid .gisub file");

            byte[] iv, storedHmac;
            using (var headerStream = new MemoryStream(data, 0, ProtectedFileFormat.HeaderSize))
                (_, iv, storedHmac, _) = ProtectedFileFormat.ReadHeaderAny(headerStream);

            // The whole file is authenticated before a byte of it is decrypted.
            Span<byte> payload = data.AsSpan(ProtectedFileFormat.HeaderSize);
            if (!ConstantTimeEquals(storedHmac, HMACSHA256.HashData(_hmacKey, payload)))
                throw new CryptographicException(
                    "HMAC verification failed — file tampered or encrypted on a different machine");

            // Decrypt in place to avoid retaining pack-sized arrays in
            // the shared pool (128 MB each for Genshin).
            using var aes = Aes.Create();
            aes.Key = _encryptionKey;
            int length = aes.DecryptCbc(payload, iv, payload, PaddingMode.PKCS7);
            return new MemoryStream(data, ProtectedFileFormat.HeaderSize, length, writable: false);
        }

        public Stream OpenDecryptStream(string encryptedPath)
        {
            // Authenticate in 64 KB chunks before exposing plaintext.
            // Two passes avoid buffering a 25+ MB matcher file.
            if (!File.Exists(encryptedPath))
                throw new FileNotFoundException("Encrypted file not found", encryptedPath);

            byte version = ProtectedFileFormat.PeekFormatVersion(encryptedPath);
            if (version != ProtectedFileFormat.HeaderVersion2ServerKey)
                throw new InvalidDataException(
                    $"Unsupported .gisub version {version} — ServerKey scheme reads v2 only.");

            EnsureKeys();

            long fileLength = new FileInfo(encryptedPath).Length;
            if (fileLength < ProtectedFileFormat.HeaderSize)
                throw new InvalidDataException("File too short to be a valid .gisub file");

            // The OS page cache usually serves the second pass.
            byte[] iv;
            byte[] storedHmac;
            using (var verifyStream = new FileStream(
                encryptedPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 65536, useAsync: false))
            {
                (_, iv, storedHmac, _) = ProtectedFileFormat.ReadHeaderAny(verifyStream);

                using (var hmacSha = new HMACSHA256(_hmacKey))
                {
                    byte[] buffer = new byte[65536];
                    int read;
                    while ((read = verifyStream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        hmacSha.TransformBlock(buffer, 0, read, null, 0);
                    }
                    hmacSha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    byte[] computedHmac = hmacSha.Hash;
                    if (!ConstantTimeEquals(storedHmac, computedHmac))
                        throw new CryptographicException(
                            "HMAC verification failed — file tampered or encrypted on a different machine");
                }
            }

            FileStream cipherStream = null;
            ICryptoTransform decryptor = null;
            Aes aes = null;
            try
            {
                cipherStream = new FileStream(
                    encryptedPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 65536, useAsync: false);
                cipherStream.Position = ProtectedFileFormat.PayloadOffset;

                aes = Aes.Create();
                aes.KeySize = 256;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = _encryptionKey;
                aes.IV = iv;

                decryptor = aes.CreateDecryptor();
                var crypto = new CryptoStream(cipherStream, decryptor, CryptoStreamMode.Read);
                var wrapper = new DisposingCryptoStream(crypto, decryptor, aes);
                cipherStream = null;
                decryptor = null;
                aes = null;
                return wrapper;
            }
            catch
            {
                try { decryptor?.Dispose(); } catch { }
                try { aes?.Dispose(); } catch { }
                try { cipherStream?.Dispose(); } catch { }
                throw;
            }
        }

        // CryptoStream leaves its transform undisposed.
        // The wrapper owns both the transform and AES instance.
        private sealed class DisposingCryptoStream : Stream
        {
            private readonly CryptoStream _inner;
            private readonly ICryptoTransform _transform;
            private readonly Aes _aes;
            private bool _disposed;

            public DisposingCryptoStream(CryptoStream inner, ICryptoTransform transform, Aes aes)
            {
                _inner = inner ?? throw new ArgumentNullException(nameof(inner));
                _transform = transform ?? throw new ArgumentNullException(nameof(transform));
                _aes = aes ?? throw new ArgumentNullException(nameof(aes));
            }

            public override bool CanRead => !_disposed && _inner.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }
            public override void Flush() => _inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) =>
                _inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) =>
                throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) =>
                throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (_disposed) return;
                _disposed = true;
                if (disposing)
                {
                    try { _inner.Dispose(); } catch { }
                    try { _transform.Dispose(); } catch { }
                    try { _aes.Dispose(); } catch { }
                }
                base.Dispose(disposing);
            }
        }

        public void EncryptFileStreaming(string plaintextPath, string encryptedPath)
        {
            if (!File.Exists(plaintextPath))
                throw new FileNotFoundException("Plaintext file not found", plaintextPath);

            using (var source = new FileStream(plaintextPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: false))
            using (var sink = OpenEncryptStream(encryptedPath))
            {
                // A 16 KB buffer bounds memory. Block streams gain little beyond about 64 KB.
                source.CopyTo(sink, 16 * 1024);

                // Commit only after a successful copy.
                // Otherwise disposal removes the incomplete temporary file.
                sink.Complete();
            }
        }

        public EncryptingStream OpenEncryptStream(string encryptedPath)
        {
            if (string.IsNullOrEmpty(encryptedPath))
                throw new ArgumentException("encryptedPath required", nameof(encryptedPath));

            EnsureKeys();

            byte[] iv = new byte[IvSizeBytes];
            RandomNumberGenerator.Fill(iv);

            var category = DetectCategory(encryptedPath);
            string tmpPath = encryptedPath + ".tmp";

            FileStream fileStream = null;
            HmacForwardingStream hmacStream = null;
            CryptoStream cryptoStream = null;
            Aes aes = null;

            try
            {
                fileStream = new FileStream(
                    tmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None,
                    65536, useAsync: false);

                // WriteHeader defaults to v1.
                // Request v2 explicitly and reserve 32 bytes for the final tag.
                byte[] placeholderHmac = new byte[32];
                ProtectedFileFormat.WriteHeaderVersion(
                    fileStream, iv, placeholderHmac, category,
                    ProtectedFileFormat.HeaderVersion2ServerKey);

                // Authenticate only ciphertext by placing the HMAC stream below AES.
                hmacStream = new HmacForwardingStream(fileStream, _hmacKey);

                aes = Aes.Create();
                aes.KeySize = 256;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = _encryptionKey;
                aes.IV = iv;

                var encryptor = aes.CreateEncryptor();
                // Keep the stream open until the writer has patched the header.
                cryptoStream = new CryptoStream(hmacStream, encryptor, CryptoStreamMode.Write, leaveOpen: true);

                return new EncryptingWriteStream(
                    cryptoStream, hmacStream, aes, fileStream,
                    tmpPath, encryptedPath);
            }
            catch
            {
                try { cryptoStream?.Dispose(); } catch { }
                try { hmacStream?.Dispose(); } catch { }
                try { aes?.Dispose(); } catch { }
                try { fileStream?.Dispose(); } catch { }
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }
        }

        public bool IsEncrypted(string filePath) =>
            ProtectedFileFormat.HasMagicHeader(filePath);

        public string GetProtectedPath(string originalPath)
        {
            if (string.IsNullOrEmpty(originalPath)) return originalPath;
            string dir = Path.GetDirectoryName(originalPath);
            string name = Path.GetFileNameWithoutExtension(originalPath);
            return Path.Combine(dir ?? "", name + ".gisub");
        }

        private void EnsureKeys()
        {
            ActivationData activation = _loadActivation();
            if (activation == null || !activation.HasDeviceFileProtectionSecret)
                throw new InvalidOperationException(
                    "ServerKeyFileProtectionService called before a server-issued "
                    + "device secret was provisioned. The foreground bootstrap "
                    + "in App.OnStartup.EnsureFileProtectionSecret must run before "
                    + "any consumer of FileProtectionFactory.Create() is built.");

            long issuedAt = activation.DeviceFileProtectionIssuedAtUnixMs ?? 0;
            int iterations = activation.DeviceFileProtectionPbkdf2Iterations;

            if (_encryptionKey != null && _hmacKey != null
                && _derivedFromIssuedAtUnixMs == issuedAt)
                return;

            lock (_keyLock)
            {
                if (_encryptionKey != null && _hmacKey != null
                    && _derivedFromIssuedAtUnixMs == issuedAt)
                    return;

                DeriveKeysLocked(activation.DeviceFileProtectionSecret, iterations);
                _derivedFromIssuedAtUnixMs = issuedAt;
            }
        }

        private void DeriveKeysLocked(byte[] deviceSecret, int iterations)
        {
            byte[] machineId = MachineFingerprint.GetFingerprint();

            // Append the machine fingerprint so a copied activation
            // alone cannot unlock files on another PC.
            byte[] combined = new byte[deviceSecret.Length + machineId.Length];
            Buffer.BlockCopy(deviceSecret, 0, combined, 0, deviceSecret.Length);
            Buffer.BlockCopy(machineId, 0, combined, deviceSecret.Length, machineId.Length);

            // The server requires PBKDF2-SHA256.
            // The managed fallback must derive identical bytes.
            byte[] source = SHA256.HashData(combined);
            if (_kdf == Pbkdf2Sha256.Shared && _lastDerived is { } last && last.Iterations == iterations && last.Source.AsSpan().SequenceEqual(source))
            {
                Array.Clear(combined, 0, combined.Length);
                (_encryptionKey, _hmacKey) = (last.EncryptionKey, last.HmacKey);
                return;
            }
            byte[] encryptionKey = _kdf.Derive(combined, machineId, iterations, KeySizeBytes);

            byte[] hmacSaltFull = new byte[machineId.Length + HmacSalt.Length];
            Buffer.BlockCopy(machineId, 0, hmacSaltFull, 0, machineId.Length);
            Buffer.BlockCopy(HmacSalt, 0, hmacSaltFull, machineId.Length, HmacSalt.Length);

            byte[] hmacKey = _kdf.Derive(combined, hmacSaltFull, iterations, KeySizeBytes);

            // Publish the pair together so a failed derivation
            // cannot expose partially initialized keys.
            _encryptionKey = encryptionKey;
            _hmacKey = hmacKey;
            if (_kdf == Pbkdf2Sha256.Shared) _lastDerived = new DerivedKeys(source, iterations, encryptionKey, hmacKey);

            // Clear this copy of the device secret before it can appear in a later heap dump.
            Array.Clear(combined, 0, combined.Length);

            Logger.Log.Info(
                $"ServerKey: derived AES + HMAC keys (iterations={iterations}, deviceSecret=<redacted, len={deviceSecret.Length}>"
                + (_kdf.UsesManagedFallback ? ", managed PBKDF2" : "") + ").");
        }

        private static bool ConstantTimeEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null) return false;
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static ProtectedFileFormat.FileCategory DetectCategory(string path)
        {
            string baseName = Path.GetFileNameWithoutExtension(path);
            if (baseName.StartsWith("TextMap", StringComparison.OrdinalIgnoreCase))
                return ProtectedFileFormat.FileCategory.CustomTranslation;
            return ProtectedFileFormat.FileCategory.GeneratedGraph;
        }
    }
}
