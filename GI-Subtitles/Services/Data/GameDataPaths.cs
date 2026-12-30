using System;
using System.IO;
using System.Text.RegularExpressions;

namespace GI_Subtitles.Services.Data
{
    /// <summary>
    /// Use the same paths for downloads and lookups.
    /// Preserve UI game name casing and uppercase language codes.
    /// </summary>
    public static partial class GameDataPaths
    {
        public static string Root => TestRoot ?? AppRoot;

        internal static string AppRoot { get; } = Common.E2EMode.DataDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Kaption");

        /// <summary>Unit tests keep their files out of the real profile: set once, before anything reads <see cref="Root"/>.</summary>
        internal static string TestRoot { get; set; }

        public static string ManifestFile => Path.Combine(Root, "manifest.json");

        public static string CrashLogFile => Path.Combine(Root, "crash.log");

        public static string GameDir(string game)
        {
            if (string.IsNullOrWhiteSpace(game))
                throw new ArgumentException("Game name required.", nameof(game));
            return Path.Combine(Root, Sanitise(game));
        }

        public static string TextMapJson(string game, string language) =>
            Path.Combine(GameDir(game), $"TextMap{Sanitise(language)}.json");

        /// <summary>R2 packs are machine-bound and cannot be copied to another PC.</summary>
        public static string TextMapGisub(string game, string language) =>
            Path.Combine(GameDir(game), $"TextMap{Sanitise(language)}.gisub");

        /// <summary>ETag / Last-Modified sidecar for conditional refetches.</summary>
        public static string TextMapMetaJson(string game, string language) =>
            Path.Combine(GameDir(game), $"TextMap{Sanitise(language)}.meta.json");

        public static string ResolveTextMap(string game, string language)
        {
            var gisub = TextMapGisub(game, language);
            if (File.Exists(gisub)) return gisub;
            var json = TextMapJson(game, language);
            if (File.Exists(json)) return json;
            return null;
        }

        /// <summary>
        /// The exact names Kaption has given what it builds from language maps: TextMapEN_TextMapPL.v2.gisub, TextMapEN_TextMapPL.gsmx.gisub.
        /// Every clean-up asks here, because a player may keep copies of their own beside them, such as TextMapEN_TextMapPLold.gsmx.gisub.
        /// </summary>
        public static bool IsBuiltFromMaps(string fileName) => BuiltFromMapsName().IsMatch(fileName);

        private const string Map = "TextMap(CHS|CHT|DE|EN|ES|FR|ID|IT|JP|KR|PL|PT|RU|TH|TR|VI)";

        [GeneratedRegex($@"^{Map}(_{Map}){{1,2}}(\.v2)?\.(json|((gsmx|kmx)\.)?gisub)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex BuiltFromMapsName();

        public static bool HasAnyTextMap(string game, string language)
            => ResolveTextMap(game, language) != null;

        /// <summary>
        /// FileProtectionHelper also checks the protected .gisub sibling of this logical path.
        /// </summary>
        public static string DialogGraphJson(string game) =>
            Path.Combine(GameDir(game), "DialogGraph.json");

        public static string NpcNamesJson(string game) =>
            Path.Combine(GameDir(game), "NpcNames.json");

        public static string QuestInfoJson(string game) =>
            Path.Combine(GameDir(game), "QuestInfo.json");

        public static string HashToDialogsJson(string game) =>
            Path.Combine(GameDir(game), "HashToDialogs.json");

        public static string TalkIndexJson(string game) =>
            Path.Combine(GameDir(game), "TalkIndex.json");

        public static string CharactersJson(string game) =>
            Path.Combine(GameDir(game), "Characters.json");

        /// <summary>
        /// Bundle v2+ stores bundle_version and extension.game to prevent
        /// loading another game's data. V1 lacks this sidecar.
        /// </summary>
        public static string BundleMetaJson(string game) =>
            Path.Combine(GameDir(game), "BundleMeta.json");

        public static void EnsureGameDir(string game) =>
            Directory.CreateDirectory(GameDir(game));

        public static void EnsureRoot() =>
            Directory.CreateDirectory(Root);

        // Reject path traversal through game and language
        // values from config, the UI or the server.
        private static string Sanitise(string segment)
        {
            if (string.IsNullOrWhiteSpace(segment)) return "_";
            var chars = segment.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                char c = chars[i];
                if (c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar
                    || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                {
                    chars[i] = '_';
                }
            }
            return new string(chars);
        }
    }
}
