using System;
using System.Security.Cryptography;
using GI_Subtitles.Common;

namespace GI_Subtitles.Services.Security
{
    // On Windows 10, CNG returned 0xc1000008 even though HMAC-SHA256 worked (KAPTION-DESKTOP-3).
    // Use the managed fallback for subsequent calls in this process.
    internal sealed class Pbkdf2Sha256
    {
        internal delegate byte[] Derivation(byte[] password, byte[] salt, int iterations, int outputLength);

        private const int HashSizeBytes = 32; // SHA-256

        public static Pbkdf2Sha256 Shared { get; } = new(NativeDerive);

        private readonly Derivation _native;
        private volatile bool _nativeFailed;

        internal Pbkdf2Sha256(Derivation native)
        {
            _native = native ?? throw new ArgumentNullException(nameof(native));
        }

        public bool UsesManagedFallback => _nativeFailed;

        public byte[] Derive(byte[] password, byte[] salt, int iterations, int outputLength)
        {
            if (!_nativeFailed)
            {
                try
                {
                    return _native(password, salt, iterations, outputLength);
                }
                catch (CryptographicException ex)
                {
                    // Warn once because the fallback recovers without intervention.
                    _nativeFailed = true;
                    Logger.Log.Warn(
                        $"PBKDF2: Windows key derivation failed (0x{ex.HResult:x8}: {ex.Message}); "
                        + "deriving the file keys in managed code from now on.");
                }
            }
            return DeriveManaged(password, salt, iterations, outputLength);
        }

        private static byte[] NativeDerive(byte[] password, byte[] salt, int iterations, int outputLength) =>
            Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, outputLength);

        // RFC 8018 §5.2 must produce the same bytes as Windows so
        // either path can reopen existing files.
        internal static byte[] DeriveManaged(byte[] password, byte[] salt, int iterations, int outputLength)
        {
            ArgumentNullException.ThrowIfNull(password);
            ArgumentNullException.ThrowIfNull(salt);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(iterations);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputLength);

            byte[] output = new byte[outputLength];
            Span<byte> u = stackalloc byte[HashSizeBytes];
            Span<byte> t = stackalloc byte[HashSizeBytes];
            Span<byte> blockIndex = stackalloc byte[4];

            // Reusing the keyed HMAC lets CNG retain the key schedule.
            using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, password);
            try
            {
                int blocks = (outputLength + HashSizeBytes - 1) / HashSizeBytes;
                for (int block = 1; block <= blocks; block++)
                {
                    // U1 = PRF(P, S || INT(i)), big-endian block index.
                    blockIndex[0] = (byte)(block >> 24);
                    blockIndex[1] = (byte)(block >> 16);
                    blockIndex[2] = (byte)(block >> 8);
                    blockIndex[3] = (byte)block;
                    hmac.AppendData(salt);
                    hmac.AppendData(blockIndex);
                    hmac.GetHashAndReset(u);
                    u.CopyTo(t);

                    // Uj = PRF(P, Uj-1); T = U1 xor U2 xor ... xor Uc.
                    for (int j = 1; j < iterations; j++)
                    {
                        hmac.AppendData(u);
                        hmac.GetHashAndReset(u);
                        for (int k = 0; k < HashSizeBytes; k++) t[k] ^= u[k];
                    }

                    int offset = (block - 1) * HashSizeBytes;
                    t.Slice(0, Math.Min(HashSizeBytes, outputLength - offset)).CopyTo(output.AsSpan(offset));
                }
                return output;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(u);
                CryptographicOperations.ZeroMemory(t);
            }
        }
    }
}
