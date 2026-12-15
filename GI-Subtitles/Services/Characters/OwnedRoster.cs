using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using GI_Subtitles.Services.Community;
using GI_Subtitles.Services.Data;

namespace GI_Subtitles.Services.Characters
{
    /// <summary>Local opt-in roster of catalog IDs. Reads and changes run only when the feature is used.</summary>
    public static class OwnedRoster
    {
        private static readonly object Gate = new();
        private const int MaxCharacters = 4096;
        private const int MaxBytes = 1024 * 1024;

        /// <summary>Raised after a successful change on the caller's thread, with the game's wire ID.</summary>
        public static event Action<string> Changed;

        public static IReadOnlyCollection<string> ForGame(string game) =>
            TryRead(game, out var ids) ? ids : Array.Empty<string>();

        public static bool TryRead(string game, out IReadOnlyCollection<string> ids)
        {
            ids = Array.Empty<string>();
            if (!TryPath(game, out string path)) return false;
            lock (Gate)
            {
                if (!Load(path, out var set)) return false;
                ids = set.ToArray();
                return true;
            }
        }

        public static bool AddRange(string game, IEnumerable<string> confirmedIds) =>
            Save(game, confirmedIds, replace: false);

        public static bool Remove(string game, string id) =>
            Save(game, new[] { id }, replace: false, remove: true);

        public static bool RemoveRange(string game, IEnumerable<string> ids) =>
            Save(game, ids, replace: false, remove: true);

        public static bool Replace(string game, IEnumerable<string> confirmedIds) =>
            Save(game, confirmedIds, replace: true);

        private static bool TryPath(string game, out string path)
        {
            path = null;
            if (string.IsNullOrEmpty(game) || game.Length > 64 ||
                !game.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_')) return false;
            path = Path.Combine(GameDataPaths.GameDir(game.ToLowerInvariant()), "owned-roster.json");
            return true;
        }

        private static bool ValidId(string id) =>
            !string.IsNullOrWhiteSpace(id) && id.Length <= 128 && id.Trim() == id && !id.Any(char.IsControl);

        private static bool Load(string path, out SortedSet<string> set)
        {
            set = new SortedSet<string>(StringComparer.Ordinal);
            try
            {
                using var file = File.OpenRead(path);
                if (file.Length > MaxBytes) return false;
                var ids = JsonSerializer.Deserialize<string[]>(file);
                if (ids == null || ids.Length > MaxCharacters || !ids.All(ValidId)) return false;
                set.UnionWith(ids);
                return true;
            }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return false; }
        }

        private static bool Save(string game, IEnumerable<string> changes, bool replace, bool remove = false)
        {
            if (!TryPath(game, out string path) || changes == null) return false;
            var ids = changes.Take(MaxCharacters + 1).ToArray();
            if (ids.Length > MaxCharacters || !ids.All(ValidId)) return false;
            lock (Gate)
            {
                if (!Load(path, out var current)) return false;
                var next = new SortedSet<string>(current, StringComparer.Ordinal);
                if (replace) next.Clear();
                if (remove) next.ExceptWith(ids);
                else next.UnionWith(ids);
                if (current.SetEquals(next)) return true;
                if (next.Count > MaxCharacters) return false;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(next);
                if (bytes.Length > MaxBytes) return false;
                try { AtomicFile.WriteAllBytes(path, bytes); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
            }
            Changed?.Invoke(game.ToLowerInvariant());
            return true;
        }
    }
}
