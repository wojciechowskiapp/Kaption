using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GI_Subtitles.Services.Security
{
    // R2 stores encrypted .gisub-dist files so storage access alone cannot expose pack contents.
    // KAPD v1 uses a reserved zero byte, a 16-byte IV and a 32-byte HMAC before AES-256-CBC PKCS7 ciphertext.
    internal static class DistributionCipher
    {
        private static readonly byte[] Magic = { 0x4B, 0x41, 0x50, 0x44 }; // "KAPD"
        private const byte ExpectedVersion = 1;
        private const int IvLength = 16;
        private const int HmacLength = 32;
        private const int HeaderLength = 4 + 1 + 1 + IvLength + HmacLength; // 54

        private const string EncLabel = "kaption-enc-v1";
        private const string HmacLabel = "kaption-hmac-v1";

        /// <summary>
        /// KAPD distinguishes distribution files from machine-bound packs and plaintext JSON.
        /// </summary>
        public static bool HasMagic(string path)
        {
            try
            {
                using (var fs = File.OpenRead(path))
                {
                    if (fs.Length < HeaderLength) return false;
                    byte[] buf = new byte[4];
                    if (fs.Read(buf, 0, 4) != 4) return false;
                    return buf[0] == Magic[0] && buf[1] == Magic[1]
                        && buf[2] == Magic[2] && buf[3] == Magic[3];
                }
            }
            catch { return false; }
        }

        public static void DecryptFileInPlace(string path, byte[] distributionKey)
        {
            DecryptFileInPlaceStreaming(path, distributionKey);
        }

        /// <summary>
        /// Two passes with 16 KB buffers avoid holding both copies of an 80 MB pack in memory.
        /// </summary>
        public static void DecryptFileInPlaceStreaming(string path, byte[] distributionKey)
        {
            if (string.IsNullOrEmpty(path))
                throw new ArgumentException("path required", nameof(path));
            if (distributionKey == null || distributionKey.Length != 32)
                throw new ArgumentException("distribution key must be 32 bytes", nameof(distributionKey));

            byte[] iv;
            byte[] storedTag;

            // Authenticate the entire ciphertext before passing any bytes to AES.
            byte[] hmacKey = DeriveLabelKey(distributionKey, HmacLabel);
            using (var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: false))
            {
                if (src.Length < HeaderLength)
                    throw new CryptographicException("blob shorter than distribution-layer header");

                byte[] header = new byte[HeaderLength];
                ReadFull(src, header, 0, HeaderLength);

                for (int i = 0; i < Magic.Length; i++)
                    if (header[i] != Magic[i])
                        throw new CryptographicException("magic mismatch — not a .gisub-dist blob");
                if (header[4] != ExpectedVersion)
                    throw new CryptographicException($"unsupported .gisub-dist version {header[4]}");

                iv = new byte[IvLength];
                Buffer.BlockCopy(header, 6, iv, 0, IvLength);
                storedTag = new byte[HmacLength];
                Buffer.BlockCopy(header, 6 + IvLength, storedTag, 0, HmacLength);

                byte[] computed;
                using (var h = new HMACSHA256(hmacKey))
                {
                    var buffer = new byte[16 * 1024];
                    int read;
                    while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        h.TransformBlock(buffer, 0, read, null, 0);
                    }
                    h.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    computed = h.Hash;
                }

                if (!ConstantTimeEquals(storedTag, computed))
                    throw new CryptographicException("distribution HMAC mismatch — file corrupted or wrong key");
            }

            // Replace the encrypted source only after the temporary plaintext file is complete.
            byte[] encKey = DeriveLabelKey(distributionKey, EncLabel);
            string tmpPath = path + ".decrypted.tmp";
            bool success = false;
            try
            {
                using (var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: false))
                using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: false))
                using (var aes = Aes.Create())
                {
                    aes.KeySize = 256;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    aes.Key = encKey;
                    aes.IV = iv;

                    src.Seek(HeaderLength, SeekOrigin.Begin);

                    using (var decryptor = aes.CreateDecryptor())
                    using (var cryptoStream = new CryptoStream(src, decryptor, CryptoStreamMode.Read, leaveOpen: true))
                    {
                        var buffer = new byte[16 * 1024];
                        int read;
                        while ((read = cryptoStream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            dst.Write(buffer, 0, read);
                        }
                    }

                    dst.Flush();
                }

                if (File.Exists(path)) File.Delete(path);
                File.Move(tmpPath, path);
                success = true;
            }
            finally
            {
                if (!success)
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                }
            }
        }

        // Even a local FileStream can return a short read before EOF.
        private static void ReadFull(Stream src, byte[] buffer, int offset, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = src.Read(buffer, offset + got, count - got);
                if (n <= 0) throw new EndOfStreamException("unexpected EOF reading .gisub-dist header");
                got += n;
            }
        }

        private static byte[] DeriveLabelKey(byte[] distKey, string label)
        {
            // Match the server's HMAC-SHA256 labels exactly.
            // The distribution key already contains 256 random bits.
            using (var h = new HMACSHA256(distKey))
                return h.ComputeHash(Encoding.UTF8.GetBytes(label));
        }

        private static bool ConstantTimeEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
