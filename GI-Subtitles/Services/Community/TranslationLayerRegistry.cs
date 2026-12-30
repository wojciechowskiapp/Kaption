using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Detection;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Community
{
    // Share fixes across the overlay, Ctrl+Q and settings by game and language.
    // Store overrides.<lang>.json and community.<lang>.json beside the packs.
    public static class TranslationLayerRegistry
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, TranslationLayers> Cache = new Dictionary<string, TranslationLayers>(StringComparer.OrdinalIgnoreCase);

        public static TranslationLayers For(string game, string language)
        {
            string folder = string.IsNullOrWhiteSpace(game) ? "Genshin" : game.Trim();
            string lang = LangOf(language);
            string key = folder + "|" + lang;
            TranslationLayers layers;
            lock (Gate)
            {
                if (Cache.TryGetValue(key, out layers)) return layers;
                string dir = GameDataPaths.GameDir(folder);
                if (TestRoot is string root) dir = Path.Combine(root, Path.GetFileName(dir));
                layers = new TranslationLayers(folder, WireGameOf(folder), lang,
                    Path.Combine(dir, $"overrides.{lang}.json"),
                    Path.Combine(dir, $"community.{lang}.json"));
                Cache[key] = layers;
            }
            _ = Task.Run(() =>
            {
                try { layers.EnsureLoaded(); }
                catch (Exception ex) { Logger.Log.Warn($"Translation fixes for {folder}/{lang} not loaded: {ex.Message}"); }
            });
            return layers;
        }

        public static string DataRoot => TestRoot ?? GameDataPaths.Root;

        /// <summary>Tests point fixes and the queue at a temporary folder; set before anything uses the registry.</summary>
        internal static string TestRoot { get; set; }

        // Resolve aliases before sending the lower-case game ID.
        public static string WireGameOf(string game)
        {
            string id = GameRegionProfile.Get(game)?.GameId;
            if (string.IsNullOrWhiteSpace(id)) id = game ?? "";
            return id.Trim().ToLowerInvariant();
        }

        /// <summary>"PL" → "pl"; anything but letters, digits and '-' is dropped, so it is safe in a file name.</summary>
        public static string LangOf(string language)
        {
            var sb = new StringBuilder();
            foreach (char c in (language ?? "").Trim().ToLowerInvariant())
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-') sb.Append(c);
            return sb.Length == 0 ? "pl" : sb.ToString();
        }
    }
}
