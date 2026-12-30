using System;
using System.Collections.Concurrent;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>
    /// Offer no download for a beta game's unpublished first pack.
    /// Show it as pending only after a successful listing.
    /// </summary>
    public static class PackAvailability
    {
        private static readonly ConcurrentDictionary<string, int> Listed = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        /// <summary>Notify subscribers on the recording thread.</summary>
        public static event Action Changed;

        public static void Record(string game, string language, int files)
        {
            if (string.IsNullOrWhiteSpace(game) || string.IsNullOrWhiteSpace(language)) return;
            string key = Key(game, language);
            bool changed = !Listed.TryGetValue(key, out int before) || (before == 0) != (files == 0);
            Listed[key] = Math.Max(0, files);
            if (changed) Changed?.Invoke();
        }

        /// <summary>An offline or unknown listing cannot prove the pack is pending.</summary>
        public static bool IsComing(string game, string language) =>
            !string.IsNullOrWhiteSpace(game) && !string.IsNullOrWhiteSpace(language) && GameRegistry.IsBeta(game)
            && Listed.TryGetValue(Key(game, language), out int files) && files == 0;

        internal static void Reset() => Listed.Clear();

        // "WuWa", "wuwa" and the aliases are one game; languages arrive as "PL" or "pl".
        private static string Key(string game, string language) =>
            (GameRegistry.Current.Find(game)?.Id ?? game.Trim().ToLowerInvariant()) + "|" + language.Trim().ToLowerInvariant();
    }
}
