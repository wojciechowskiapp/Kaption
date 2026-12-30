using System;
using System.Collections.Generic;
using System.IO;

namespace GI_Subtitles.Services.Security
{
    /// <summary>
    /// Local packs and matcher data are bound to a server-issued
    /// device secret and the machine fingerprint.
    /// </summary>
    public interface IFileProtectionService
    {
        /// <summary>The caller decides when to remove the plaintext source.</summary>
        void EncryptFile(string plaintextPath, string encryptedPath);

        /// <summary>Plaintext stays in memory. Dispose the returned stream after use.</summary>
        MemoryStream DecryptToStream(string encryptedPath);

        /// <summary>
        /// Verify the HMAC before returning any plaintext. Dispose this forward-only stream to release both layers.
        /// Prefer streaming for large maps and indexes. Use the buffered variant when seeking is required.
        /// </summary>
        Stream OpenDecryptStream(string encryptedPath);

        bool IsEncrypted(string filePath);

        void EncryptBytes(byte[] plaintext, string encryptedPath);

        string GetProtectedPath(string originalPath);

        /// <summary>
        /// After a successful write call Complete before disposal to replace the target atomically.
        /// On failure dispose without completing to discard the temporary file. Streaming needs about 16 KB of buffers.
        /// </summary>
        EncryptingStream OpenEncryptStream(string encryptedPath);

        /// <summary>
        /// Streaming encryption leaves the source in place for the caller to remove.
        /// </summary>
        void EncryptFileStreaming(string plaintextPath, string encryptedPath);
    }

    public abstract class EncryptingStream : Stream
    {
        /// <summary>Complete is idempotent. Skipping it aborts the write on disposal.</summary>
        public abstract void Complete();
    }

    /// <summary>
    /// Only languages shipped with the game are public.
    /// Treat unlisted languages as protected translations.
    /// </summary>
    public static class LanguageClassification
    {
        private static readonly HashSet<string> PublicLanguageCodes = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase)
        {
            "EN", "CHS", "CHT", "JP", "KR", "DE", "ES", "FR", "ID", "PT", "RU", "TH", "VI"
        };

        public static bool IsCustomLanguage(string langCode)
        {
            if (string.IsNullOrEmpty(langCode)) return false;
            return !PublicLanguageCodes.Contains(langCode);
        }

        // Generated graphs and indexes require protection in every language.
        private static readonly HashSet<string> ProtectedFileNames = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase)
        {
            "DialogGraph",
            "HashToDialogs",
            "NpcNames",
            "TalkIndex",
            "QuestInfo",
            "CharacterProfiles"
        };

        public static bool ShouldProtectFile(string fileName, string outputLanguage)
        {
            if (string.IsNullOrEmpty(fileName)) return false;

            string baseName = Path.GetFileNameWithoutExtension(fileName);

            if (ProtectedFileNames.Contains(baseName))
                return true;

            if (baseName.StartsWith("TextMap", StringComparison.OrdinalIgnoreCase))
            {
                // An input map such as TextMapEN is public.
                // A merged map containing a custom language must be protected.
                if (!string.IsNullOrEmpty(outputLanguage) && IsCustomLanguage(outputLanguage))
                {
                    if (baseName.IndexOf(outputLanguage, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }

            return false;
        }
    }
}
