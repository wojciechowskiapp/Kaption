using System;
using System.IO;

namespace GI_Subtitles.Services.Security
{
    /// <summary>
    /// GISB v1 and v2 share a 54-byte header with version, category, random IV and HMAC-SHA256 over ciphertext.
    /// The payload uses AES-256-CBC with PKCS7 padding.
    /// </summary>
    public static class ProtectedFileFormat
    {
        public static readonly byte[] Magic = { 0x47, 0x49, 0x53, 0x42 }; // "GISB"

        /// <summary>v1: keys derived from embedded AppSecret + machine fingerprint.</summary>
        public const byte HeaderVersion1Legacy = 1;

        /// <summary>Version 3 is reserved for an unsupported matcher cache.</summary>
        public const byte HeaderVersion3Legacy = 3;

        /// <summary>v2: keys derived from server-issued device secret + machine fingerprint.</summary>
        public const byte HeaderVersion2ServerKey = 2;

        /// <summary>
        /// WriteHeader defaults to v1 for compatibility.
        /// Server-key writers must explicitly request v2.
        /// </summary>
        public const byte CurrentVersion = HeaderVersion1Legacy;

        public const int HeaderSize = 4 + 1 + 1 + 16 + 32; // 54 bytes

        public const int VersionOffset = 4;
        public const int CategoryOffset = 5;
        public const int IvOffset = 6;
        public const int HmacOffset = 22;
        public const int PayloadOffset = 54;

        public enum FileCategory : byte
        {
            CustomTranslation = 0,
            GeneratedGraph = 1,
            Reserved = 2
        }

        public static void WriteHeaderVersion(
            Stream stream,
            byte[] iv,
            byte[] hmac,
            FileCategory category,
            byte version)
        {
            if (iv == null || iv.Length != 16)
                throw new ArgumentException("IV must be 16 bytes", nameof(iv));
            if (hmac == null || hmac.Length != 32)
                throw new ArgumentException("HMAC must be 32 bytes", nameof(hmac));
            if (version != HeaderVersion1Legacy && version != HeaderVersion2ServerKey)
                throw new ArgumentOutOfRangeException(nameof(version), version, "Unsupported header version");

            stream.Write(Magic, 0, Magic.Length);
            stream.WriteByte(version);
            stream.WriteByte((byte)category);
            stream.Write(iv, 0, iv.Length);
            stream.Write(hmac, 0, hmac.Length);
        }

        public static (byte version, byte[] iv, byte[] hmac, FileCategory category)
            ReadHeaderAny(Stream stream)
        {
            var header = new byte[HeaderSize];
            int bytesRead = 0;
            while (bytesRead < HeaderSize)
            {
                int read = stream.Read(header, bytesRead, HeaderSize - bytesRead);
                if (read == 0)
                    throw new InvalidDataException("File too short — not a valid .gisub file");
                bytesRead += read;
            }

            if (header[0] != Magic[0] || header[1] != Magic[1] ||
                header[2] != Magic[2] || header[3] != Magic[3])
            {
                throw new InvalidDataException("Invalid file format — missing GISB magic header");
            }

            byte version = header[VersionOffset];
            if (version != HeaderVersion1Legacy && version != HeaderVersion2ServerKey)
                throw new InvalidDataException($"Unsupported .gisub version: {version}");

            var category = (FileCategory)header[CategoryOffset];

            var iv = new byte[16];
            Buffer.BlockCopy(header, IvOffset, iv, 0, 16);

            var hmac = new byte[32];
            Buffer.BlockCopy(header, HmacOffset, hmac, 0, 32);

            return (version, iv, hmac, category);
        }

        public static bool HasMagicHeader(string filePath)
        {
            try
            {
                using (var stream = File.OpenRead(filePath))
                {
                    if (stream.Length < HeaderSize)
                        return false;

                    // Even a local stream can return a short read before EOF (CA2022).
                    Span<byte> magic = stackalloc byte[4];
                    stream.ReadExactly(magic);
                    return magic[0] == Magic[0] && magic[1] == Magic[1] &&
                           magic[2] == Magic[2] && magic[3] == Magic[3];
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Zero means missing, truncated or unrecognized. An open failure must propagate because it says nothing
        /// about file contents. This probe does not verify the HMAC.
        /// </summary>
        public static byte PeekFormatVersion(string filePath)
        {
            try
            {
                using (var stream = File.OpenRead(filePath))
                {
                    if (stream.Length < HeaderSize)
                        return 0;

                    Span<byte> head = stackalloc byte[5];
                    stream.ReadExactly(head);
                    if (head[0] != Magic[0] || head[1] != Magic[1] ||
                        head[2] != Magic[2] || head[3] != Magic[3])
                        return 0;
                    return head[4];
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or EndOfStreamException)
            {
                return 0;
            }
        }
    }
}
