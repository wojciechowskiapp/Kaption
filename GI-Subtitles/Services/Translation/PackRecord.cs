using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Network;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>
    /// The .packinfo sidecar binds plaintext and published hashes to a local size and write time.
    /// A changed file invalidates the record so it cannot be relabelled using another pack's hash.
    /// </summary>
    public sealed class PackRecord
    {
        public const string Suffix = ".packinfo";

        /// <summary>SHA-256 (hex) of the decrypted pack bytes, or null when not known yet.</summary>
        public string PackSha256 { get; set; }
        /// <summary>The manifest's file_sha256 of the dist file this pack was installed from.</summary>
        public string DistSha256 { get; set; }
        public long DistSize { get; set; }
        public long LocalSize { get; set; }
        public long LocalWriteUtcTicks { get; set; }

        public static string PathFor(string packPath) => packPath + Suffix;

        public static PackRecord Read(string packPath)
        {
            try
            {
                string path = PathFor(packPath);
                if (string.IsNullOrEmpty(packPath) || !File.Exists(path) || !File.Exists(packPath)) return null;
                var record = JsonSerializer.Deserialize<PackRecord>(File.ReadAllText(path), JsonDefaults.Options);
                var info = new FileInfo(packPath);
                if (record == null || record.LocalSize != info.Length || record.LocalWriteUtcTicks != info.LastWriteTimeUtc.Ticks)
                    return null;
                return record;
            }
            catch (Exception ex)
            {
                Logger.Log.Info($"PackRecord: {packPath}{Suffix} unreadable ({ex.Message}); treating the pack as unrecorded.");
                return null;
            }
        }

        public static void Write(string packPath, string packSha256, string distSha256, long distSize)
        {
            try
            {
                var info = new FileInfo(packPath);
                if (!info.Exists) return;
                var record = new PackRecord
                {
                    PackSha256 = packSha256,
                    DistSha256 = distSha256,
                    DistSize = distSize,
                    LocalSize = info.Length,
                    LocalWriteUtcTicks = info.LastWriteTimeUtc.Ticks,
                };
                string path = PathFor(packPath);
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(record, JsonDefaults.Indented));
                File.Move(path + ".tmp", path, overwrite: true);
            }
            catch (Exception ex)
            {
                // A missing record only costs another download.
                Logger.Log.Warn($"PackRecord: could not write {packPath}{Suffix}: {ex.Message}");
            }
        }

        public static string Sha256OfFile(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        }

        public static string Sha256OfStream(Stream stream) => Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public enum PackSyncAction
    {
        UpToDate,
        /// <summary>A version change alone requires no download or index rebuild.</summary>
        Relabel,
        Download,
    }

    public static class PackSyncDecision
    {
        public static (PackSyncAction Action, string Reason) Decide(
            DictionarySyncService.ManifestEntry existing, bool localExists, FileMetadata meta, PackRecord record, Func<string> localPackSha)
        {
            if (existing == null) return (PackSyncAction.Download, "new");
            if (!localExists) return (PackSyncAction.Download, "cache-missing");
            if (existing.Refetch) return (PackSyncAction.Download, "the installed pack cannot be read");

            bool sameVersion = string.Equals(existing.Version, meta.Version, StringComparison.Ordinal);
            bool shaMatches = !string.IsNullOrEmpty(existing.FileSha256)
                && string.Equals(existing.FileSha256, meta.Sha256, StringComparison.OrdinalIgnoreCase);
            if (sameVersion && shaMatches) return (PackSyncAction.UpToDate, "up-to-date");

            // Prefer the server's plaintext hash when available.
            string serverPack = meta.ContentSha256;
            if (!string.IsNullOrEmpty(serverPack))
            {
                string local = record?.PackSha256;
                if (string.IsNullOrEmpty(local)) local = localPackSha?.Invoke();
                if (!string.IsNullOrEmpty(local) && string.Equals(local, serverPack, StringComparison.OrdinalIgnoreCase))
                    return (PackSyncAction.Relabel, "pack_sha256 matches the installed pack");
                return (PackSyncAction.Download, string.IsNullOrEmpty(local) ? "installed pack unreadable" : "content changed (pack_sha256 differs)");
            }

            // Without it, the updater may still reuse the same
            // published file under a new version.
            if (record != null && !string.IsNullOrEmpty(record.DistSha256)
                && string.Equals(record.DistSha256, meta.Sha256, StringComparison.OrdinalIgnoreCase) && record.DistSize == meta.Size)
                return (PackSyncAction.Relabel, "same published file (file_sha256 and size)");

            string reason = !sameVersion ? $"version {existing.Version}→{meta.Version}"
                : string.IsNullOrEmpty(existing.FileSha256) ? "sha-unrecorded (legacy manifest)" : "content-changed (sha differs)";
            return (PackSyncAction.Download, reason);
        }
    }
}
