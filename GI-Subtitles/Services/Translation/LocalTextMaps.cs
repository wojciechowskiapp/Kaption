using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Translation
{
    internal enum MapFailure { MissingSource, MissingTarget, Incomplete, TooLarge, Invalid, NoMatches, Storage, Memory, Reimport }

    internal sealed class LocalMapException(MapFailure reason) : Exception
    {
        public MapFailure Reason { get; } = reason;
    }

    /// <summary>Reads only named, player-selected TextMaps. Other games use minted IDs, not this ID space.</summary>
    internal static class LocalTextMaps
    {
        internal const int MaxEntries = 1_000_000;
        internal const int MaxLineLength = 4096;
        private const long MaxBytes = 256L << 20; // per language, including Medium and split files

        // The game can provide more translated tables than the recognizers can safely read.
        // Never allow a source just because it is a valid target for some other game.
        private static string[] Languages(string game)
        {
            if (string.IsNullOrEmpty(game)) return [];
            return GameDataUpdateService.UpstreamMirrorOf(game) switch
            {
                GameDesktop.MirrorGenshin => ["EN", "JP", "ES", "CHS", "CHT", "DE", "FR", "ID", "IT", "KR", "PT", "RU", "TH", "TR", "VI"],
                GameDesktop.MirrorStarRail => ["EN", "JP", "ES", "CHS", "CHT", "DE", "FR", "ID", "KR", "PT", "RU", "TH", "VI"],
                _ => []
            };
        }

        private static bool CanRead(string code) => code == "EN" || LocalSourceText.NeedsExactMatch(code);

        public static string[] Sources(string game) => Array.FindAll(Languages(game), CanRead);

        public static string[] Targets(string game, string source)
        {
            string[] languages = Languages(game);
            if (!CanRead(source) || Array.IndexOf(languages, source) < 0) return [];
            return Array.FindAll(languages, code => code != source);
        }

        public static Dictionary<string, string> Join(string game, string source, string target,
            string folder, string gameDirectory)
        {
            if (Array.IndexOf(Targets(game, source), target) < 0)
                throw new LocalMapException(MapFailure.Invalid);
            bool genshin = GameDataUpdateService.UpstreamMirrorOf(game) == GameDesktop.MirrorGenshin;
            var targetFiles = Files(folder, target, genshin);
            var sourceFiles = Files(folder, source, genshin);
            if (targetFiles.Count == 0)
            {
                var installed = Path.Combine(gameDirectory, $"TextMap{target}.json");
                if (target != "EN" || sourceFiles.Count == 0 || !File.Exists(installed))
                    throw new LocalMapException(MapFailure.MissingTarget);
                targetFiles.Add(installed);
            }
            if (sourceFiles.Count == 0)
            {
                // Kaption's installed source already includes the Medium shard, if available.
                var installed = Path.Combine(gameDirectory, $"TextMap{source}.json");
                if (!File.Exists(installed)) throw new LocalMapException(MapFailure.MissingSource);
                sourceFiles.Add(installed);
            }

            // Avoid building two large ID maps and the normalized OCR index beside a running
            // game if only a few hundred MB are free. The matcher has a separate reload guard.
            long bytes = 0;
            foreach (var paths in new[] { sourceFiles, targetFiles })
            {
                long side = 0;
                foreach (string path in paths)
                    if ((side += new FileInfo(path).Length) > MaxBytes) throw new LocalMapException(MapFailure.TooLarge);
                bytes += side;
            }
            if (bytes > 1 << 20 && ReloadMemoryGuard.AvailableBytes() < ReloadMemoryGuard.HeadroomBytes + 6 * bytes)
                throw new LocalMapException(MapFailure.Memory);
            var inputs = Read(sourceFiles, genshin);
            var outputs = Read(targetFiles, genshin);
            // The OCR matcher sees normalized text, never an upstream numeric ID. Leave ambiguous
            // lines out entirely instead of arbitrarily showing one speaker's translation for another.
            var unique = new Dictionary<string, (string Key, string Text)>(StringComparer.Ordinal);
            // Exact indexes keep all spellings, including a veto (empty value)
            // where one spelling had conflicting translations. A nickname can
            // collide with those spellings only after expansion on this PC.
            var literals = new Dictionary<string, string>(StringComparer.Ordinal);
            bool exact = LocalSourceText.NeedsExactMatch(source);
            int shared = 0;
            foreach (var (id, raw) in inputs)
            {
                if (!outputs.TryGetValue(id, out string value)) continue;
                shared++;
                if (raw.Length is 0 or > MaxLineLength || value.Length is 0 or > MaxLineLength) continue;
                string key = PackKeyText.Clean(raw);
                string text = PackKeyText.Clean(value);
                if (key.Length == 0 || text.Length == 0) continue;
                bool unchanged = text == key;
                // The selected name belongs in memory only. Persist a reversible
                // template so changing the name never requires importing the files again.
                string template = exact && key.Contains("{NICKNAME}", StringComparison.Ordinal) ? key : null;
                if (exact)
                {
                    key = template ?? LocalSourceText.Key(key, source);
                    if (key.Length == 0) continue;
                    if (unchanged || (!literals.TryAdd(key, text) && literals[key] != text)) literals[key] = "";
                    continue;
                }
                string normalized = OptimizedMatcher.NormalizeInput(key, true);
                if (normalized.Length == 0) continue;
                if (!unique.TryAdd(normalized, (unchanged ? null : key, text)) && unique[normalized].Text != text)
                    unique[normalized] = default;
            }

            if (shared * 2 < Math.Min(inputs.Count, outputs.Count))
                throw new LocalMapException(MapFailure.NoMatches);
            if (exact)
            {
                foreach (string value in literals.Values)
                    if (value.Length != 0) return literals;
                throw new LocalMapException(MapFailure.NoMatches);
            }
            var pairs = new Dictionary<string, string>(unique.Count, StringComparer.Ordinal);
            foreach (var (key, text) in unique.Values)
                if (key != null) pairs.Add(key, text);
            if (pairs.Count == 0) throw new LocalMapException(MapFailure.NoMatches);
            return pairs;
        }

        private static List<string> Files(string folder, string language, bool genshin)
        {
            var files = new List<string>(4);
            Add("TextMap" + language);
            // A standalone Medium shard must not shadow the installed primary.
            int primary = files.Count;
            if (genshin) Add("TextMap_Medium" + language);
            if (primary == 0 && files.Count != 0) throw new LocalMapException(MapFailure.Incomplete);
            return files;

            void Add(string stem)
            {
                string path = Path.Combine(folder, stem);
                bool whole = File.Exists(path + ".json");
                bool first = File.Exists(path + "_0.json");
                bool second = File.Exists(path + "_1.json");
                if (first != second || (whole && first) || File.Exists(path + "_2.json"))
                    throw new LocalMapException(MapFailure.Incomplete);
                if (whole) files.Add(path + ".json");
                if (first)
                {
                    files.Add(path + "_0.json");
                    files.Add(path + "_1.json");
                }
            }
        }

        private static Dictionary<ulong, string> Read(List<string> paths, bool genshin)
        {
            var values = new Dictionary<ulong, string>();
            long remaining = MaxBytes;
            int entries = 0;
            var seen = new HashSet<ulong>();
            bool medium = false;
            foreach (var path in paths)
            {
                if (!medium && Path.GetFileName(path).StartsWith("TextMap_Medium", StringComparison.Ordinal))
                {
                    // Same precedence as the upstream mirror: Medium replaces Small, never vice versa.
                    medium = true;
                    seen.Clear();
                }
                using var file = File.OpenRead(path);
                remaining -= file.Length;
                if (remaining < 0) throw new LocalMapException(MapFailure.TooLarge);
                using var reader = Open(file);
                Require(reader.Read() && reader.TokenType == JsonTokenType.StartObject);
                int start = entries;
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (++entries > MaxEntries) throw new LocalMapException(MapFailure.TooLarge);
                    Require(ulong.TryParse(reader.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out ulong id));
                    Require((!genshin || id <= uint.MaxValue) && seen.Add(id) && reader.Read());
                    values[id] = Value(reader);
                }
                Require(entries > start && reader.TokenType == JsonTokenType.EndObject && !reader.Read());
            }
            return values;
        }

        internal static Utf8StreamJsonReader Open(Stream file) =>
            new(file, strict: true, maxBufferSize: 128 << 10);

        private static string Value(Utf8StreamJsonReader reader)
        {
            if (reader.TokenType == JsonTokenType.String) return reader.GetString();
            if (reader.TokenType == JsonTokenType.Null) return "";
            Require(reader.TokenType == JsonTokenType.StartObject);
            string text = null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                string field = reader.GetString();
                Require(reader.Read());
                if (field is "value" or "text" or "str")
                {
                    Require(reader.TokenType == JsonTokenType.String && text == null);
                    text = reader.GetString();
                }
                else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    reader.Skip();
            }
            Require(text != null && reader.TokenType == JsonTokenType.EndObject);
            return text;
        }

        internal static void Require(bool valid)
        {
            if (!valid) throw new LocalMapException(MapFailure.Invalid);
        }
    }
}
