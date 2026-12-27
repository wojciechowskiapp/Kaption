using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Community;

namespace GI_Subtitles.Core.Config
{
    /// <summary>
    /// The settings file and its values in memory: how they load at a start and when a save may write. <see cref="Config"/>
    /// keeps one for the player's Config.json; tests make their own on a scratch folder.
    /// </summary>
    internal sealed class SettingsStore(string file)
    {
        private readonly object _saveLock = new();
        private bool _writesHeld;
        private bool _saveFailing;
        // The load found no file and could not create one: until a save does, the file is created, never swapped in.
        private bool _createPending;

        public string FilePath { get; } = Path.GetFullPath(file);
        public Dictionary<string, JsonNode> Values { get; } = new();
        /// <summary>Guards <see cref="Values"/>.</summary>
        public object Gate { get; } = new();

        /// <summary>True when the file could not be read at the load: this run saves nothing, so nothing replaces it.</summary>
        public bool WritesHeld
        {
            get { lock (_saveLock) return _writesHeld; }
        }

        /// <summary>
        /// Reads an older build's <paramref name="legacyFile"/> (values only), then the settings file. Never throws for a
        /// file or folder that cannot be read or written: the run goes on with what it could read.
        /// </summary>
        public Config.LoadOutcome Load(string legacyFile = null)
        {
            if (legacyFile != null && !string.Equals(Path.GetFullPath(legacyFile), FilePath, StringComparison.OrdinalIgnoreCase))
                Config.ReadSettings(legacyFile, isSettingsFile: false, Values, Gate);

            var outcome = Config.ReadSettings(FilePath, isSettingsFile: true, Values, Gate);
            // With no file in place the first one is created, never swapped in: another start may have restored or
            // written one meanwhile, and then that one is read instead.
            if (outcome is Config.LoadOutcome.Missing or Config.LoadOutcome.SetAside && !CreateIfAbsent())
                outcome = Config.ReadSettings(FilePath, isSettingsFile: true, Values, Gate);
            switch (outcome)
            {
                case Config.LoadOutcome.Unreadable:
                case Config.LoadOutcome.Unrestored:
                case Config.LoadOutcome.NotKept:
                    lock (_saveLock) _writesHeld = true;
                    // Defaults, as the start-up dialog says: nothing from an older build's file either.
                    lock (Gate) Values.Clear();
                    Logger.Log.Warn($"Settings: {Path.GetFileName(FilePath)} is kept as it is; this run uses default settings " +
                                    "and saves none, and the next start reads the file again.");
                    break;
                case Config.LoadOutcome.Empty:
                    Save();
                    break;
            }
            return outcome;
        }

        /// <summary>
        /// Writes the values, whole (see <see cref="AtomicFile"/>). False when nothing was written: the load could not read
        /// the file, or the folder cannot be written now (said once, and the next save tries again).
        /// </summary>
        public bool Save()
        {
            // One save at a time, its snapshot taken inside: the file always ends with the newest settings, and two
            // threads never fight over the file (in place, the second one threw "being used by another process").
            lock (_saveLock)
            {
                if (_writesHeld) return false;
                string text;
                lock (Gate)
                {
                    text = Config.ToText(Values);
                }
                try
                {
                    if (_createPending)
                    {
                        if (!AtomicFile.TryCreate(FilePath, text))
                        {
                            // A file appeared that this run never read (another start, a sync tool): it is kept.
                            _writesHeld = true;
                            Logger.Log.Warn($"Settings: {Path.GetFileName(FilePath)} appeared while this run could not write; " +
                                            "it is kept as it is, this run saves no settings, and the next start reads it.");
                            return false;
                        }
                        _createPending = false;
                    }
                    else
                    {
                        // Never in place: a save cut by a crash, the updater's forced stop or a power loss leaves the old
                        // file or the new one, whole (a temp file flushed to disk, then swapped in).
                        AtomicFile.WriteAllText(FilePath, text);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    NoteSaveFailed(ex);
                    return false;
                }
                if (_saveFailing)
                {
                    _saveFailing = false;
                    Logger.Log.Info("Settings are saved again.");
                }
                return true;
            }
        }

        /// <summary>
        /// Removes what the player asked to delete: the keys here and in the file, and their values in the copies of it
        /// kept aside (a damaged file, a save that did not finish), whose other settings stay. False when some of it is
        /// still on the disk.
        /// </summary>
        public bool Erase(params string[] keys)
        {
            var values = new Regex("(\"(?:" + string.Join("|", keys.Select(Regex.Escape)) + ")\"\\s*:\\s*)(?:\"[^\"]*\"?|[^,}\\s]+)");
            lock (_saveLock)
            {
                bool gone = !_writesHeld, removed = false;
                lock (Gate)
                {
                    foreach (string key in keys) removed |= Values.Remove(key);
                }
                // Also when an earlier save is still owed: the file may hold what is already gone here.
                if (removed || _saveFailing) gone &= Save();
                FileInfo[] copies = [];
                try { copies = new DirectoryInfo(Path.GetDirectoryName(FilePath)).GetFiles(Path.GetFileName(FilePath) + ".*"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Log.Warn($"Settings: the kept copies of {Path.GetFileName(FilePath)} could not be listed: {ex.Message}");
                    gone = false;
                }
                foreach (var copy in copies)
                {
                    if (string.Equals(copy.FullName, FilePath, StringComparison.OrdinalIgnoreCase)) continue;
                    try // each on its own: one that is held must not keep the value in the others
                    {
                        string text = File.ReadAllText(copy.FullName), erased = values.Replace(text, "$1\"\"");
                        if (erased == text) continue;
                        DateTime written = copy.LastWriteTimeUtc; // orders the copies, the newest ones are kept
                        AtomicFile.WriteAllText(copy.FullName, erased);
                        File.SetLastWriteTimeUtc(copy.FullName, written);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Logger.Log.Warn($"Settings: a kept copy of {Path.GetFileName(FilePath)} could not be cleaned: {ex.Message}");
                        gone = false;
                    }
                }
                return gone;
            }
        }

        // True when nothing more is needed (written, or the folder cannot be written now); false when a file is already
        // there and should be read.
        private bool CreateIfAbsent()
        {
            lock (_saveLock)
            {
                string text;
                lock (Gate)
                {
                    text = Config.ToText(Values);
                }
                try
                {
                    return AtomicFile.TryCreate(FilePath, text);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    NoteSaveFailed(ex);
                    _createPending = true;
                    return true;
                }
            }
        }

        // A read-only profile, a full disk or a sync tool holding the folder: expected, and it clears. Said once.
        private void NoteSaveFailed(Exception ex)
        {
            if (!_saveFailing)
                Logger.Log.Warn($"Settings could not be saved ({ex.Message}); Kaption keeps them in memory and tries again at the next save.");
            _saveFailing = true;
        }
    }
}
