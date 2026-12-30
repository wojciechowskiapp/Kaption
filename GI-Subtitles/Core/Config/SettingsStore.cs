using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Community;

namespace GI_Subtitles.Core.Config
{
    internal sealed class SettingsStore(string file)
    {
        private readonly object _saveLock = new();
        private bool _writesHeld;
        private bool _saveFailing;
        // Use create-only writes until the first save succeeds.
        private bool _createPending;

        public string FilePath { get; } = Path.GetFullPath(file);
        public Dictionary<string, JsonNode> Values { get; } = new();
        // Protects Values.
        public object Gate { get; } = new();

        // Never overwrite a file this run could not read.
        public bool WritesHeld
        {
            get { lock (_saveLock) return _writesHeld; }
        }

        // Load older values first so the current settings file wins.
        public Config.LoadOutcome Load(string legacyFile = null)
        {
            if (legacyFile != null && !string.Equals(Path.GetFullPath(legacyFile), FilePath, StringComparison.OrdinalIgnoreCase))
                Config.ReadSettings(legacyFile, isSettingsFile: false, Values, Gate);

            var outcome = Config.ReadSettings(FilePath, isSettingsFile: true, Values, Gate);
            // Create exclusively. Another instance may have restored the file since we checked.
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

        // A slider sends dozens of values a second: one write follows the last of them.
        private const int SaveDelayMs = 400;
        private Timer _timer;
        private long? _saveAt;

        internal void SetDeferred(string key, JsonNode value)
        {
            lock (Gate)
            {
                Values[key] = value;
                _saveAt = Environment.TickCount64 + SaveDelayMs;
                _timer ??= new Timer(_ => FlushPending(whenDue: true));
                _timer.Change(SaveDelayMs, Timeout.Infinite);
            }
        }

        internal bool FlushPending(bool whenDue = false) => Save(pendingOnly: true, whenDue);

        public bool Save() => Save(pendingOnly: false, whenDue: false);

        private bool Save(bool pendingOnly, bool whenDue)
        {
            // Take the snapshot inside the save lock so an older write cannot finish last.
            lock (_saveLock)
            {
                if (_writesHeld) return false;
                string text;
                lock (Gate)
                {
                    if (pendingOnly && _saveAt == null) return true;
                    if (whenDue && _saveAt - Environment.TickCount64 is > 0 and var remaining)
                    {
                        _timer.Change((int)remaining, Timeout.Infinite);
                        return true;
                    }
                    text = Config.ToText(Values);
                    _saveAt = null;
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
                        // Atomic replacement keeps one complete file even after power loss.
                        AtomicFile.WriteAllText(FilePath, text);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lock (Gate) _saveAt ??= Environment.TickCount64; // still owed: the exit writes it at the latest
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

        // Erasure includes backups and interrupted saves.
        // Return false if any copy still holds the value.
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

        // False means another writer created the file and we must read it.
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

        // Report transient write failures once and retry on the next save.
        private void NoteSaveFailed(Exception ex)
        {
            if (!_saveFailing)
                Logger.Log.Warn($"Settings could not be saved ({ex.Message}); Kaption keeps them in memory and tries again at the next save.");
            _saveFailing = true;
        }
    }
}
