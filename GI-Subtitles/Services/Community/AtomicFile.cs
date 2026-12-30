using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Community
{
    // Flush a sibling temporary file before swapping it in so a crash leaves a complete copy.
    internal static class AtomicFile
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        internal enum RestoreResult
        {
            NothingToRestore,
            Restored,
            /// <summary>An unfinished save is there but could not be read: it may be the only copy, and it is kept.</summary>
            Unreadable,
            AlreadyThere,
        }

        public static void WriteAllText(string path, string contents) =>
            WriteAllBytes(path, Utf8NoBom.GetBytes(contents ?? string.Empty));

        public static void WriteAllBytes(string path, byte[] bytes)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("path required", nameof(path));
            bytes ??= Array.Empty<byte>();
            string full = Path.GetFullPath(path);
            string dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string temp = full + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            try
            {
                using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }
            }
            catch
            {
                TryDelete(temp);
                throw;
            }
            try
            {
                Swap(temp, full);
            }
            catch
            {
                // ERROR_UNABLE_TO_MOVE_REPLACEMENT can leave the temporary file
                // as the only copy. Keep it for recovery.
                if (File.Exists(full)) TryDelete(temp);
                else Logger.Log.Warn($"{Path.GetFileName(full)} was not saved; the new copy is kept as {Path.GetFileName(temp)}.");
                throw;
            }
            KeepLeftovers(full);
        }

        // A scanner or indexer can hold the target for a moment; a short retry covers that.
        private static void Swap(string temp, string target)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (File.Exists(target)) File.Replace(temp, target, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    else File.Move(temp, target, overwrite: true);
                    return;
                }
                catch (Exception ex) when (attempt < 3 && (ex is IOException || ex is UnauthorizedAccessException))
                {
                    Thread.Sleep(40 * attempt);
                }
            }
        }

        public static bool RecoverInterruptedSave(string path) =>
            RestoreInterruptedSave(path) is RestoreResult.Restored or RestoreResult.AlreadyThere;

        // Restore the newest valid save. Never discard an unreadable
        // candidate because it may be the only copy.
        public static RestoreResult RestoreInterruptedSave(string path, Func<byte[], bool> accepts = null)
        {
            // Allow about half a second for a scanner to release the new file.
            for (int attempt = 1; ; attempt++)
            {
                RestoreResult result = TryRestore(path, accepts, lastAttempt: attempt == RestoreAttempts);
                if (result != RestoreResult.Unreadable || attempt == RestoreAttempts) return result;
                Thread.Sleep(100 * attempt);
            }
        }

        private const int RestoreAttempts = 3;

        private static RestoreResult TryRestore(string path, Func<byte[], bool> accepts, bool lastAttempt)
        {
            string full;
            FileInfo[] saves;
            try
            {
                full = Path.GetFullPath(path);
                string dir = Path.GetDirectoryName(full);
                if (File.Exists(full)) return RestoreResult.AlreadyThere;
                if (string.IsNullOrEmpty(dir)) return RestoreResult.NothingToRestore;
                saves = new DirectoryInfo(dir).GetFiles(Path.GetFileName(full) + ".*.tmp");
                if (saves.Length == 0) return RestoreResult.NothingToRestore;
                Array.Sort(saves, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            }
            catch (DirectoryNotFoundException)
            {
                return RestoreResult.NothingToRestore;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Not knowing is not "nothing there": a save after this must not hide an unfinished one.
                if (lastAttempt) Logger.Log.Warn($"Could not look for an unfinished save of {Path.GetFileName(path)}: {ex.Message}");
                return RestoreResult.Unreadable;
            }
            foreach (var save in saves)
            {
                byte[] bytes;
                try
                {
                    bytes = File.ReadAllBytes(save.FullName);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // It may be the newest copy: an older one is not taken in its place.
                    if (!lastAttempt) return RestoreResult.Unreadable;
                    Logger.Log.Warn($"Could not restore {Path.GetFileName(full)} from {save.Name}, a save that did not finish " +
                                    $"({ex.Message}); that file is kept and moved aside by a later save.");
                    return RestoreResult.Unreadable;
                }
                if (accepts != null && !accepts(bytes))
                {
                    Logger.Log.Warn($"{save.Name}, a save that did not finish, is not whole; it is not restored.");
                    continue;
                }
                try
                {
                    File.Move(save.FullName, full); // never over a file: another start may have put one back first
                    Logger.Log.Warn($"{Path.GetFileName(full)} was restored from a save that did not finish.");
                    KeepLeftovers(full);
                    return RestoreResult.Restored;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // A scanner may block renaming but allow reading.
                    // Never overwrite another instance's recovery.
                    try
                    {
                        if (!PublishCopy(full, bytes))
                        {
                            Logger.Log.Warn($"{Path.GetFileName(full)} was put back by something else first; that file is read instead.");
                            return RestoreResult.AlreadyThere;
                        }
                        Logger.Log.Warn($"{Path.GetFileName(full)} was restored from a copy of a save that did not finish ({ex.Message}).");
                        return RestoreResult.Restored;
                    }
                    catch (Exception copyEx) when (copyEx is IOException || copyEx is UnauthorizedAccessException)
                    {
                        if (!lastAttempt) return RestoreResult.Unreadable;
                        Logger.Log.Warn($"Could not restore {Path.GetFileName(full)} from {save.Name}, a save that did not finish " +
                                        $"({copyEx.Message}); that file is kept and moved aside by a later save.");
                        return RestoreResult.Unreadable;
                    }
                }
            }
            return RestoreResult.NothingToRestore;
        }

        // False means another writer created the file first. Other failures propagate.
        public static bool TryCreate(string path, string contents)
        {
            string full = Path.GetFullPath(path);
            string dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            return PublishCopy(full, Utf8NoBom.GetBytes(contents ?? string.Empty));
        }

        private static bool PublishCopy(string full, byte[] bytes)
        {
            string staged = full + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".staged";
            try
            {
                using (var fs = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }
                File.Move(staged, full, overwrite: false);
                return true;
            }
            catch (IOException) when (File.Exists(full))
            {
                return false;
            }
            finally
            {
                TryDelete(staged);
            }
        }

        internal const int KeptAsideCopies = 3;

        // Move damaged files to .bad so the next load starts clean. Timestamp additional copies.
        public static bool SetAside(string path)
        {
            try
            {
                // True only once it is moved: a file that seems gone may only be out of reach, and then it is not kept.
                string backup = BackupName(path);
                File.Move(path, backup);
                KeepNewestCopies(path, backup);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Logger.Log.Warn($"Could not set the damaged {Path.GetFileName(path)} aside: {ex.Message}");
                return false;
            }
        }

        // Preserve unfinished saves as <name>.unrestored-<UTC>-<id> outside cleanup and recovery patterns.
        // Only ReplaceFileW's own ~RF<hex>.TMP files contain no player data and can be deleted.
        private static void KeepLeftovers(string full)
        {
            try
            {
                string dir = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(dir)) return;
                foreach (string leftover in Directory.EnumerateFiles(dir, Path.GetFileName(full) + ".*.tmp"))
                    KeepUnrestored(full, leftover);
                foreach (string leftover in Directory.EnumerateFiles(dir, Path.GetFileName(full) + "~RF*.TMP")) TryDelete(leftover);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Logger.Log.Warn($"Could not tidy the temp files of {Path.GetFileName(full)}: {ex.Message}");
            }
        }

        private static void KeepUnrestored(string full, string leftover)
        {
            string id = Path.GetFileNameWithoutExtension(leftover);
            id = id.Substring(id.LastIndexOf('.') + 1);
            string kept = full + ".unrestored-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + id;
            try
            {
                File.Move(leftover, kept);
                Logger.Log.Warn($"The unfinished save {Path.GetFileName(leftover)} was kept as {Path.GetFileName(kept)}.");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Still held: tried again at the next save, never deleted.
            }
        }

        // If a lock prevents moving a damaged file, preserve the bytes
        // already read before another save replaces it.
        public static string KeepCopyAside(string path, string contents)
        {
            string backup = BackupName(path);
            try
            {
                WriteAllText(backup, contents);
                KeepNewestCopies(path, backup);
                return backup;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Logger.Log.Warn($"Could not keep a copy of the damaged {Path.GetFileName(path)}: {ex.Message}");
                return null;
            }
        }

        private static string BackupName(string path)
        {
            string backup = path + ".bad";
            if (!File.Exists(backup)) return backup;
            string stamped = path + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
            backup = stamped + ".bad";
            for (int n = 2; File.Exists(backup); n++) backup = stamped + "-" + n + ".bad";
            return backup;
        }

        // Order backups by original write time and always keep the new copy.
        private static void KeepNewestCopies(string path, string justMade)
        {
            try
            {
                string full = Path.GetFullPath(path);
                string dir = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(dir)) return;
                string made = Path.GetFullPath(justMade);
                var older = new List<FileInfo>();
                // Only the names BackupName makes: "<name>.bad", "<name>.<UTC>.bad", "<name>.<UTC>-<n>.bad".
                var ours = new Regex("^" + Regex.Escape(Path.GetFileName(full)) + @"(\.\d{17}(-\d+)?)?\.bad$", RegexOptions.IgnoreCase);
                foreach (var copy in new DirectoryInfo(dir).EnumerateFiles(Path.GetFileName(full) + ".*"))
                    if (ours.IsMatch(copy.Name) && !string.Equals(copy.FullName, made, StringComparison.OrdinalIgnoreCase))
                        older.Add(copy);
                if (older.Count < KeptAsideCopies) return;
                older.Sort((a, b) => b.LastWriteTimeUtc != a.LastWriteTimeUtc
                    ? b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc)
                    : string.CompareOrdinal(b.Name, a.Name));
                for (int i = KeptAsideCopies - 1; i < older.Count; i++) TryDelete(older[i].FullName);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Logger.Log.Warn($"Could not tidy the kept-aside copies of {Path.GetFileName(path)}: {ex.Message}");
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { Logger.Log.Warn($"Could not delete temp file {Path.GetFileName(path)}: {ex.Message}"); }
        }
    }
}
