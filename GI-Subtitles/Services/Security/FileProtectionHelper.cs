using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using GI_Subtitles.Common;

namespace GI_Subtitles.Services.Security
{
    public sealed class FileProtectionHelper
    {
        private readonly IFileProtectionService _protection;

        public FileProtectionHelper(IFileProtectionService protection)
        {
            _protection = protection ?? throw new ArgumentNullException(nameof(protection));
        }

        public (string path, bool isEncrypted) ResolveFile(string jsonPath)
        {
            string gisubPath = _protection.GetProtectedPath(jsonPath);

            if (File.Exists(gisubPath))
                return (gisubPath, true);

            if (File.Exists(jsonPath))
                return (jsonPath, false);

            return (null, false);
        }

        /// <summary>
        /// The caller owns the returned stream, including when reading plaintext.
        /// </summary>
        public Stream OpenForReading(string jsonPath)
        {
            var (resolvedPath, isEncrypted) = ResolveFile(jsonPath);

            if (resolvedPath == null)
                throw new FileNotFoundException($"Neither .gisub nor .json found for: {jsonPath}");

            if (isEncrypted)
            {
                return _protection.DecryptToStream(resolvedPath);
            }
            else
            {
                return File.OpenRead(resolvedPath);
            }
        }

        public Dictionary<string, string> LoadDictionary(string jsonPath,
            IProgress<(int percent, string message)> progress = null,
            int progressMin = 0, int progressMax = 100)
        {
            var (resolvedPath, isEncrypted) = ResolveFile(jsonPath);
            if (resolvedPath == null)
                return null;

            var dict = new Dictionary<string, string>();

            using (var stream = isEncrypted
                ? (Stream)_protection.DecryptToStream(resolvedPath)
                : File.OpenRead(resolvedPath))
            {
                long totalSize = stream.Length;
                var buffer = new byte[64 * 1024];
                int bytesInBuffer = 0;
                bool isFinalBlock = false;
                bool bomChecked = false;
                var state = new JsonReaderState(DictionaryReaderOptions);
                string pendingKey = null;

                while (!isFinalBlock)
                {
                    if (bytesInBuffer == buffer.Length)
                        Array.Resize(ref buffer, buffer.Length * 2);

                    int read = stream.Read(buffer, bytesInBuffer, buffer.Length - bytesInBuffer);
                    isFinalBlock = read == 0;
                    bytesInBuffer += read;

                    if (!bomChecked && bytesInBuffer >= 3)
                    {
                        bomChecked = true;
                        if (buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                        {
                            Buffer.BlockCopy(buffer, 3, buffer, 0, bytesInBuffer - 3);
                            bytesInBuffer -= 3;
                        }
                    }

                    int consumed = ReadDictionarySegment(
                        buffer, bytesInBuffer, isFinalBlock, ref state, ref pendingKey,
                        dict, stream, totalSize, progress, progressMin, progressMax);

                    if (consumed < bytesInBuffer)
                        Buffer.BlockCopy(buffer, consumed, buffer, 0, bytesInBuffer - consumed);
                    bytesInBuffer -= consumed;
                }
            }

            return dict;
        }

        private static readonly JsonReaderOptions DictionaryReaderOptions = new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        private static int ReadDictionarySegment(
            byte[] buffer, int length, bool isFinalBlock,
            ref JsonReaderState state, ref string pendingKey,
            Dictionary<string, string> dict, Stream stream, long totalSize,
            IProgress<(int percent, string message)> progress, int progressMin, int progressMax)
        {
            var reader = new Utf8JsonReader(new ReadOnlySpan<byte>(buffer, 0, length), isFinalBlock, state);

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    pendingKey = reader.GetString();
                    continue;
                }

                if (pendingKey == null)
                    continue;

                if (reader.TokenType == JsonTokenType.StartObject || reader.TokenType == JsonTokenType.StartArray)
                    dict[pendingKey] = null;
                else
                    dict[pendingKey] = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();

                pendingKey = null;

                if (progress != null && dict.Count % 5000 == 0)
                {
                    long pos = stream.CanSeek ? stream.Position : 0;
                    int pct = totalSize > 0
                        ? (int)(progressMin + (pos * (double)(progressMax - progressMin) / totalSize))
                        : progressMin;
                    progress.Report((pct, $"Loading dictionary... {dict.Count:N0} entries"));
                }
            }

            state = reader.CurrentState;
            return (int)reader.BytesConsumed;
        }

        /// <summary>
        /// Protect custom translations. Public language maps may stay plaintext.
        /// </summary>
        public void SaveDictionary(Dictionary<string, string> dict, string jsonPath,
            string outputLanguage)
        {
            string json = JsonSerializer.Serialize(dict, JsonDefaults.Options);
            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);

            if (LanguageClassification.ShouldProtectFile(jsonPath, outputLanguage))
            {
                string gisubPath = _protection.GetProtectedPath(jsonPath);
                _protection.EncryptBytes(jsonBytes, gisubPath);

                if (File.Exists(jsonPath))
                {
                    try { File.Delete(jsonPath); } catch { }
                }
            }
            else
            {
                File.WriteAllBytes(jsonPath, jsonBytes);
            }
        }

        /// <summary>Generated graph data always requires protection.</summary>
        public void SaveProtectedJson(string jsonPath, object data)
        {
            var json = JsonSerializer.Serialize(data, data?.GetType() ?? typeof(object), JsonDefaults.Options);
            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);

            string gisubPath = _protection.GetProtectedPath(jsonPath);
            _protection.EncryptBytes(jsonBytes, gisubPath);

            if (File.Exists(jsonPath))
            {
                try { File.Delete(jsonPath); } catch { }
            }
        }

        public bool FileExists(string jsonPath)
        {
            string gisubPath = _protection.GetProtectedPath(jsonPath);
            return File.Exists(gisubPath) || File.Exists(jsonPath);
        }

        public void MigrateExistingFiles(string gameDataDir, string outputLanguage)
        {
            List<string> filesToMigrate;
            try { filesToMigrate = FilesToMigrate(gameDataDir, outputLanguage); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The subtitles are read by name and may still open.
                Logger.Log.Warn($"Could not list {gameDataDir}, files of an old version stay as they are: {ex.Message}");
                return;
            }

            if (filesToMigrate.Count == 0)
                return;

            Logger.Log.Info($"Migrating {filesToMigrate.Count} files to encrypted format...");

            Parallel.ForEach(filesToMigrate,
                new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
                file =>
                {
                    try
                    {
                        string gisubPath = _protection.GetProtectedPath(file);
                        _protection.EncryptFile(file, gisubPath);

                        File.Delete(file);

                        Logger.Log.Info($"Migrated: {Path.GetFileName(file)} -> {Path.GetFileName(gisubPath)}");
                    }
                    catch (Exception ex)
                    {
                        Logger.Log.Error($"Failed to migrate {Path.GetFileName(file)}: {ex.Message}");
                    }
                });

            Logger.Log.Info("File migration complete");
        }

        /// <summary>Plain files of old versions that have no protected copy yet.</summary>
        internal List<string> FilesToMigrate(string gameDataDir, string outputLanguage) => !Directory.Exists(gameDataDir) ? [] :
            Directory.GetFiles(gameDataDir, "*.json")
                .Where(file => LanguageClassification.ShouldProtectFile(Path.GetFileName(file), outputLanguage)
                    && !File.Exists(_protection.GetProtectedPath(file)))
                .ToList();

        public void DeleteBothVariants(string jsonPath)
        {
            try
            {
                if (File.Exists(jsonPath))
                    File.Delete(jsonPath);

                string gisubPath = _protection.GetProtectedPath(jsonPath);
                if (File.Exists(gisubPath))
                    File.Delete(gisubPath);
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Failed to delete file variants: {ex.Message}");
            }
        }
    }
}
