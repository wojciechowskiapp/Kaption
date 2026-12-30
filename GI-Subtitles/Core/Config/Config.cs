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
    public static class Config
    {
        // E2E isolation takes precedence over an inherited test directory
        // to protect the player's profile.
        private static readonly string SettingsFolder =
            GI_Subtitles.Common.E2EMode.IsActive ? Services.Data.GameDataPaths.Root
            : Environment.GetEnvironmentVariable("KAPTION_CONFIG_DIR") is string dir && dir.Length > 0
                ? dir
                : Services.Data.GameDataPaths.Root;
        private static readonly string SettingsFile = Path.Combine(SettingsFolder, "Config.json");

        internal static string SettingsFilePath => SettingsFile;
        // Declared after SettingsFile: static initializers run in order.
        private static readonly SettingsStore Store = new SettingsStore(SettingsFile);
        private static readonly Dictionary<string, JsonNode> _settings = Store.Values;
        private static readonly object _settingsLock = Store.Gate;

        // Never save defaults over settings that could not be read at startup.
        public static bool SettingsUnreadable => Store.WritesHeld;

        internal static readonly JsonDocumentOptions ParseOptions = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        // Hand-edited settings can contain quoted numbers.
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

        internal enum LoadOutcome
        {
            Loaded,
            Missing,
            Empty,
            SetAside,
            Broken,
            // An interrupted save could not be restored.
            Unrestored,
            // The existing file could not be read after retries.
            Unreadable,
            // The malformed file could not be backed up.
            NotKept,
        }

        private const int ReadAttempts = 5;           // about a second in all: 100 + 200 + 300 + 400 ms between tries
        private const int ReadRetryStepMs = 100;

        // Recover the newest valid interrupted save before creating a file.
        // Preserve the last copy on any failure.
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
                // A failed swap can leave the temporary file as the only copy.
                switch (AtomicFile.RestoreInterruptedSave(file, IsSettingsDocument))
                {
                    case AtomicFile.RestoreResult.Unreadable: return LoadOutcome.Unrestored;
                    case AtomicFile.RestoreResult.NothingToRestore: return LoadOutcome.Missing;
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
                // Temporary locks should not trigger crash reports.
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
                // Preserve partial settings for recovery. Empty files have nothing to recover.
                if (isSettingsFile && !string.IsNullOrWhiteSpace(json))
                {
                    if (AtomicFile.SetAside(file))
                    {
                        Logger.Log.Warn($"{Path.GetFileName(file)} did not read and was kept as {Path.GetFileName(file)}.bad; settings start from defaults.");
                        return LoadOutcome.SetAside;
                    }
                    // If the file cannot be moved, back up the bytes already read.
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

        // Scanners and backup tools can briefly deny access.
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

        // Settings must be a single JSON object.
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
                if (!_settings.TryGetValue(key, out var token) || token == null) return defaultValue;
                if (!Parsed<T>.Kept) return ValueOf(token, key, defaultValue);
                if (Parsed<T>.Values.TryGetValue(key, out var kept) && ReferenceEquals(kept.Token, token)) return kept.Value;
                if (!TryParse(token, key, out T value)) return defaultValue;
                Parsed<T>.Values[key] = (token, value);
                return value;
            }
        }

        // The reading loop asks for its pacing many times a second: a value is parsed once, and again only after it changed.
        private static class Parsed<T>
        {
            public static readonly bool Kept = typeof(T).IsPrimitive || typeof(T) == typeof(string);
            public static readonly Dictionary<string, (JsonNode Token, T Value)> Values = [];
        }

        internal static T ValueOf<T>(JsonNode token, string key, T defaultValue)
        {
            return token != null && TryParse(token, key, out T value) ? value : defaultValue;
        }

        private static bool TryParse<T>(JsonNode token, string key, out T value)
        {
            try
            {
                value = token.Deserialize<T>(ReadOptions);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Config.Get<{typeof(T).Name}>(\"{key}\") failed: {ex.Message}");
                value = default;
                return false;
            }
        }

        internal static void SetDeferred<T>(string key, T value) =>
            Store.SetDeferred(key, JsonSerializer.SerializeToNode(value, JsonDefaults.Options));

        /// <summary>True when everything set so far is on the disk.</summary>
        internal static bool FlushPending() => Store.FlushPending();

        public static void Set<T>(string key, T value)
        {
            lock (_settingsLock)
            {
                _settings[key] = JsonSerializer.SerializeToNode(value, JsonDefaults.Options);
            }
            Save();
        }

        // Save related values atomically. Null removes a key.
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

        // An explicit value overrides the profile default for every game.
        public static bool Has(string key)
        {
            lock (_settingsLock)
            {
                return _settings.ContainsKey(key);
            }
        }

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
