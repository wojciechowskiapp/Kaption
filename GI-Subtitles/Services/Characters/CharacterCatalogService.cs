using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Security;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Characters
{
    // Distinguish an unavailable download from a damaged catalog even though both yield no characters.
    public enum CatalogLoadState
    {
        NotLoaded,
        Missing,
        Loaded,
        Unreadable,
    }

    public static class CharacterCatalogService
    {
        private static readonly ConcurrentDictionary<string, Lazy<Task<CharacterCatalog>>> Cache =
            new ConcurrentDictionary<string, Lazy<Task<CharacterCatalog>>>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, Lazy<Task<CharacterCatalog>>> Names = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, CatalogLoadState> States =
            new ConcurrentDictionary<string, CatalogLoadState>(StringComparer.OrdinalIgnoreCase);

        public static CatalogLoadState StateOf(string game) =>
            game != null && States.TryGetValue(game, out var s) ? s : CatalogLoadState.NotLoaded;

        /// <summary>Raised (on the caller's thread) after a game's data was replaced.</summary>
        public static event Action<string> CatalogChanged;

        public static Task<CharacterCatalog> GetAsync(string game)
        {
            if (string.IsNullOrWhiteSpace(game)) return Task.FromResult(CharacterCatalog.Empty);
            return Cache.GetOrAdd(game, g => new Lazy<Task<CharacterCatalog>>(() => Task.Run(() => LoadFromDisk(g)))).Value;
        }

        /// <summary>
        /// Names, pictures and release days for a row of portraits. The full data stays in memory once read, and it is
        /// several megabytes: this takes it from there when a page has already asked for it (also while that read is still
        /// going, so the file is not read twice at once), and otherwise keeps nothing.
        /// </summary>
        public static Task<CharacterCatalog> NamesAsync(string game)
        {
            if (string.IsNullOrWhiteSpace(game)) return Task.FromResult(CharacterCatalog.Empty);
            return Cache.TryGetValue(game, out var full) && (StateOf(game) == CatalogLoadState.Loaded || !full.Value.IsCompleted) ? full.Value
                : Names.GetOrAdd(game, g => new(() => Task.Run(() => LoadFromDisk(g, namesOnly: true)))).Value;
        }

        public static void Invalidate(string game)
        {
            if (string.IsNullOrWhiteSpace(game)) return;
            Cache.TryRemove(game, out _);
            Names.TryRemove(game, out _);
            try { CatalogChanged?.Invoke(game); }
            catch (Exception ex) { Logger.Log.Warn($"CatalogChanged handler failed: {ex.Message}"); }
        }

        private static CharacterCatalog LoadFromDisk(string game, bool namesOnly = false)
        {
            try
            {
                string path = GameDataPaths.CharactersJson(game);
                var helper = new FileProtectionHelper(FileProtectionFactory.Create());
                if (!helper.FileExists(path))
                {
                    if (!namesOnly) States[game] = CatalogLoadState.Missing;
                    return CharacterCatalog.Empty;
                }
                using (Stream s = helper.OpenForReading(path))
                {
                    // Config may hold an alias ("Zenless"); the section carries the wire id ("zzz").
                    string expected = GI_Subtitles.Services.Detection.GameRegionProfile.Get(game)?.GameId ?? game;
                    var catalog = CharacterCatalog.Load(s, expected, namesOnly);
                    if (namesOnly)
                    {
                        if (catalog.IsEmpty) Names.TryRemove(game, out _); // the next look reads it again
                        return catalog;
                    }
                    Logger.Log.Info($"Character data for {game}: {catalog.Characters.Count} characters (v{catalog.GameVersion}).");
                    States[game] = catalog.IsEmpty ? CatalogLoadState.Unreadable : CatalogLoadState.Loaded;
                    return catalog;
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Character data for {game} not loaded: {ex.Message}");
                if (namesOnly)
                {
                    Names.TryRemove(game, out _);
                    return CharacterCatalog.Empty;
                }
                States[game] = CatalogLoadState.Unreadable;
                Cache.TryRemove(game, out _); // a file held for a moment: the next look reads it again
                return CharacterCatalog.Empty;
            }
        }
    }
}
