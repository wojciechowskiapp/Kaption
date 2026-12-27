using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Community;

namespace GI_Subtitles.Core.Config
{
    /// <summary>
    /// Configuration management class
    /// </summary>
    public static class Config
    {
        // KAPTION_CONFIG_DIR is for tests: they point the settings at a temporary folder, never a real profile.
        // The E2E mode's folder wins over it, so an inherited override cannot pull the suite's app elsewhere.
        private static readonly string SettingsFolder =
            GI_Subtitles.Common.E2EMode.IsActive ? Services.Data.GameDataPaths.Root
            : Environment.GetEnvironmentVariable("KAPTION_CONFIG_DIR") is string dir && dir.Length > 0
                ? dir
                : Services.Data.GameDataPaths.Root;
        private static readonly string SettingsFile = Path.Combine(SettingsFolder, "Config.json");

        /// <summary>The settings file this process reads and writes (tests check what lands there).</summary>
        internal static string SettingsFilePath => SettingsFile;
        // Declared after SettingsFile: static initializers run in order.
        private static readonly SettingsStore Store = new SettingsStore(SettingsFile);
        private static readonly Dictionary<string, JsonNode> _settings = Store.Values;
        private static readonly object _settingsLock = Store.Gate;

        /// <summary>
        /// True when Config.json is there but could not be read at this start (something held it): the run uses defaults
        /// and saves nothing, so the player's file is read again at the next start.
        /// </summary>
        public static bool SettingsUnreadable => Store.WritesHeld;

        internal static readonly JsonDocumentOptions ParseOptions = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        /// <summary>
        /// Config.json is hand-editable, so a numeric setting may legitimately
        /// arrive quoted; <see cref="JsonNumberHandling.AllowReadingFromString"/>
        /// keeps those files loading.
        /// </summary>
        private static readonly JsonSerializerOptions ReadOptions = new JsonSerializerOptions(JsonDefaults.Options)
        {
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
        };

        static Config()
        {
            // Nothing here may throw: a failed type initializer would end every later settings read for the process.
            try
            {
                Store.Load(legacyFile: "Config.json");
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Settings did not load ({ex.GetType().Name}: {ex.Message}); this run starts from defaults.");
            }
        }

        /// <summary>What <see cref="ReadSettings"/> did with a settings file.</summary>
        internal enum LoadOutcome
        {
            Loaded,
            Missing,
            Empty,
            SetAside,
            Broken,
            /// <summary>Config.json is missing and the save that should be in its place could not be read: kept, nothing saved this run.</summary>
            Unrestored,
            /// <summary>Config.json is there but could not be opened or read after a few tries: nothing saved this run.</summary>
            Unreadable,
            /// <summary>Config.json does not parse and could be neither moved nor copied aside: nothing saved this run.</summary>
            NotKept,
        }

        private const int ReadAttempts = 5;           // about a second in all: 100 + 200 + 300 + 400 ms between tries
        private const int ReadRetryStepMs = 100;

        /// <summary>
        /// Reads <paramref name="file"/> into <paramref name="into"/>. For the settings file, never destroys the last
        /// copy of the player's settings: a save that did not finish is restored first, the newest one that parses (one
        /// that cannot be read is <see cref="LoadOutcome.Unrestored"/>: settings start from defaults, that file is kept and
        /// this run saves nothing, see <see cref="AtomicFile.RestoreInterruptedSave"/>); a file that cannot be opened is
        /// <see cref="LoadOutcome.Unreadable"/>, left as it is; and a file that opens but does not parse is set aside as
        /// <c>Config.json.bad</c> before anything writes a new one (<see cref="LoadOutcome.NotKept"/> when no copy could be
        /// kept).
        /// </summary>
        internal static LoadOutcome ReadSettings(string file, bool isSettingsFile, Dictionary<string, JsonNode> into, object gate)
        {
            // The read itself decides "missing": File.Exists says false for a file it is denied, too.
            string json;
            try
            {
                json = ReadWithRetries(file);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                if (!isSettingsFile) return LoadOutcome.Missing;
                // A save whose swap failed leaves its new copy in a temp file and no Config.json: take that copy back.
                switch (AtomicFile.RestoreInterruptedSave(file, IsSettingsDocument))
                {
                    case AtomicFile.RestoreResult.Unreadable: return LoadOutcome.Unrestored;
                    case AtomicFile.RestoreResult.NothingToRestore: return LoadOutcome.Missing;
                    // Restored, or AlreadyThere (another start put it back first): read what is in place now.
                }
                try
                {
                    json = ReadWithRetries(file);
                }
                catch (Exception again) when (again is IOException or UnauthorizedAccessException)
                {
                    Logger.Log.Warn($"{Path.GetFileName(file)} was restored but could not be read ({again.Message}); it is left as it is.");
                    return LoadOutcome.Unreadable;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Expected and self-healing (something holds the file): a warning, never an error report.
                Logger.Log.Warn($"{Path.GetFileName(file)} could not be read ({ex.Message}); it is left as it is.");
                return LoadOutcome.Unreadable;
            }

            try
            {
                if (!(JsonNode.Parse(json, documentOptions: ParseOptions) is JsonObject jo))
                    throw new JsonException($"Config file is not a JSON object: {file}");
                if (jo.Count == 0)
                    return LoadOutcome.Empty;
                lock (gate)
                {
                    foreach (var prop in jo)
                    {
                        into[prop.Key] = prop.Value?.DeepClone();
                    }
                }
                return LoadOutcome.Loaded;
            }
            catch (Exception ex)
            {
                Logger.Log.Error(ex);
                // A partial file still holds most settings: keep it for the player (or support) instead of letting the
                // next save write over it. An empty one holds nothing worth keeping.
                if (isSettingsFile && !string.IsNullOrWhiteSpace(json))
                {
                    if (AtomicFile.SetAside(file))
                    {
                        Logger.Log.Warn($"{Path.GetFileName(file)} did not read and was kept as {Path.GetFileName(file)}.bad; settings start from defaults.");
                        return LoadOutcome.SetAside;
                    }
                    // Held so it cannot be moved: keep what was read instead. Nothing is saved over it at load (the swap
                    // would fail while it is held); a later save may replace it, the copy stays.
                    if (AtomicFile.KeepCopyAside(file, json) is string copy)
                    {
                        Logger.Log.Warn($"{Path.GetFileName(file)} did not read and a copy was kept as {Path.GetFileName(copy)}; settings start from defaults.");
                        return LoadOutcome.Broken;
                    }
                    // Neither moved nor copied: it is the only copy, so nothing may write over it this run.
                    Logger.Log.Warn($"{Path.GetFileName(file)} did not read and no copy of it could be kept; it is left as it is.");
                    return LoadOutcome.NotKept;
                }
                return LoadOutcome.Broken;
            }
        }

        // A sharing violation, a denied open or a transient I/O error clears within moments when a scanner or a backup
        // holds the file; anything still failing after the last try is the caller's to report.
        private static string ReadWithRetries(string file)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return File.ReadAllText(file);
                }
                catch (Exception ex) when (attempt < ReadAttempts
                                           && ex is (IOException or UnauthorizedAccessException)
                                           && ex is not (FileNotFoundException or DirectoryNotFoundException))
                {
                    Thread.Sleep(ReadRetryStepMs * attempt);
                }
            }
        }

        /// <summary>True when <paramref name="utf8"/> is what <see cref="ReadSettings"/> would load: one JSON object.</summary>
        internal static bool IsSettingsDocument(byte[] utf8)
        {
            try
            {
                return JsonNode.Parse(Encoding.UTF8.GetString(utf8).TrimStart('﻿'), documentOptions: ParseOptions) is JsonObject;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        public static void Save() => Store.Save();

        /// <summary>The text <see cref="Save"/> writes for these settings (the player-file tests pin it).</summary>
        internal static string ToText(IEnumerable<KeyValuePair<string, JsonNode>> settings)
        {
            var jo = new JsonObject();
            foreach (var kv in settings)
            {
                jo[kv.Key] = kv.Value?.DeepClone();
            }
            return jo.ToJsonString(JsonDefaults.Indented);
        }

        public static T Get<T>(string key, T defaultValue = default)
        {
            lock (_settingsLock)
            {
                return _settings.TryGetValue(key, out var token) ? ValueOf(token, key, defaultValue) : defaultValue;
            }
        }

        /// <summary>One stored value as <see cref="Get{T}"/> reads it (the player-file tests read samples through it).</summary>
        internal static T ValueOf<T>(JsonNode token, string key, T defaultValue)
        {
            if (token == null) return defaultValue;
            try { return token.Deserialize<T>(ReadOptions); }
            catch (Exception ex) { Logger.Log.Error($"Config.Get<{typeof(T).Name}>(\"{key}\") failed: {ex.Message}"); }
            return defaultValue;
        }

        public static void Set<T>(string key, T value)
        {
            lock (_settingsLock)
            {
                _settings[key] = JsonSerializer.SerializeToNode(value, JsonDefaults.Options);
            }
            Save();
        }

        /// <summary>
        /// Sets several keys and writes the file once, so values that belong together (a reading and what is owed
        /// for it) are never on disk one without the other. A null value removes its key.
        /// </summary>
        public static void SetMany(IEnumerable<KeyValuePair<string, object>> values)
        {
            if (values == null) return;
            lock (_settingsLock)
            {
                foreach (var kv in values)
                {
                    if (kv.Value == null) _settings.Remove(kv.Key);
                    else _settings[kv.Key] = JsonSerializer.SerializeToNode(kv.Value, kv.Value.GetType(), JsonDefaults.Options);
                }
            }
            Save();
        }

        /// <summary>
        /// True when <paramref name="key"/> is explicitly present in Config.json.
        /// Use this to distinguish "user has not touched this setting" (fall back
        /// to per-game profile defaults) from "user has explicitly pinned a
        /// value" (honour it regardless of profile recommendation).
        /// </summary>
        public static bool Has(string key)
        {
            lock (_settingsLock)
            {
                return _settings.ContainsKey(key);
            }
        }

        /// <summary>
        /// Remove a key from Config. Used by one-shot migrations that want to
        /// revert an install to the "never touched this setting" state so the
        /// game-profile default can take over. No-op when the key is absent.
        /// </summary>
        public static void Remove(string key)
        {
            bool removed;
            lock (_settingsLock)
            {
                removed = _settings.Remove(key);
            }
            if (removed) Save();
        }

        /// <summary>Removes keys here and in every kept copy of Config.json; false when some of it is still on the disk.</summary>
        internal static bool Erase(params string[] keys) => Store.Erase(keys);

        public static int GetPad(int defaultValue = 0)
        {
            lock (_settingsLock)
            {
                if (_settings.TryGetValue("Pad", out var token) && token != null)
                {
                    try
                    {
                        if (token is JsonArray)
                        {
                            var padArray = token.Deserialize<int[]>(ReadOptions);
                            if (padArray != null && padArray.Length > 0)
                            {
                                return padArray[0];
                            }
                        }
                        else
                        {
                            return token.Deserialize<int>(ReadOptions);
                        }
                    }
                    catch (Exception ex) { Logger.Log.Error($"Config.GetPad failed: {ex.Message}"); }
                }
            }
            return defaultValue;
        }

        public static int GetPadHorizontal(int defaultValue = 0)
        {
            lock (_settingsLock)
            {
                if (_settings.TryGetValue("Pad", out var token) && token != null)
                {
                    try
                    {
                        if (token is JsonArray)
                        {
                            var padArray = token.Deserialize<int[]>(ReadOptions);
                            if (padArray != null && padArray.Length > 1)
                            {
                                return padArray[1];
                            }
                        }
                    }
                    catch (Exception ex) { Logger.Log.Error($"Config.GetPadHorizontal failed: {ex.Message}"); }
                }
            }
            return defaultValue;
        }
    }
}
