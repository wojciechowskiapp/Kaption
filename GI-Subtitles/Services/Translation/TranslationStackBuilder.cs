using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Runtime;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Security;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Translation
{
    internal sealed class TranslationStackRequest
    {
        public string Game { get; init; }
        public string InputLanguage { get; init; }
        public string OutputLanguage { get; init; }
        public LocalSubtitlePair LocalPair { get; init; }
        public string Source => LocalPair?.Source ?? InputLanguage;
        public string Target => LocalPair?.Target ?? OutputLanguage;
        public string UserName { get; init; }
        public string LocalPlayerName { get; init; }
        public bool Renew { get; init; }
        /// <summary>Leave most CPU capacity to the game during a live rebuild.</summary>
        public bool Live { get; init; }
        public FileProtectionHelper ProtectionHelper { get; init; }
        public IFileProtectionService ProtectionService { get; init; }
        public string GameDirectory { get; init; }
        public IProgress<(int percent, string message)> DictionaryProgress { get; init; }
        public IProgress<(int percent, string message)> MatcherProgress { get; init; }
    }

    internal sealed class TranslationDictionary
    {
        public Dictionary<string, string> Entries { get; init; } = new();
    }

    internal sealed record UnreadablePack(string Language, FileRepair Why);

    internal sealed class TranslationDictionaryException : Exception
    {
        public TranslationDictionaryException(Exception inner) : base(inner?.Message, inner) { }
    }

    // Swap the dictionary and its matcher as one unit.
    internal sealed class BuiltStack
    {
        public Dictionary<string, string> Dictionary { get; init; }
        public OptimizedMatcher Matcher { get; init; }
    }

    internal static class TranslationStackSwap
    {
        /// <summary>
        /// The caller retires the previous matcher. A retained context must forget translations from the old dictionary
        /// because the hot cache takes precedence over the new matcher.
        /// </summary>
        public static OptimizedMatcher Swap(
            ref Dictionary<string, string> dictionary, ref OptimizedMatcher matcher, ref IGameDialogueContext context,
            BuiltStack stack, IGameDialogueContext newContext, bool resetStayingContext)
        {
            var previous = matcher;
            dictionary = stack.Dictionary;
            matcher = stack.Matcher;
            if (newContext != null) context = newContext;
            else if (resetStayingContext) context?.Reset();
            return previous;
        }
    }

    // Build new objects in isolation so startup and reload can choose when to publish them.
    internal static class TranslationStackBuilder
    {
        public static bool FilesPresent(string gameDirectory, string input, string output)
        {
            // Public mirrors provide plaintext maps.
            // A server translation such as Polish can be a protected .gisub.
            static bool Has(string dir, string language) =>
                File.Exists(Path.Combine(dir, $"TextMap{language}.gisub")) || File.Exists(Path.Combine(dir, $"TextMap{language}.json"));
            if (!Has(gameDirectory, input)) return false;
            if (!Has(gameDirectory, output)) return false;
            return true;
        }

        public static bool FilesPresent(TranslationStackRequest r) => r.LocalPair is { } pair
            ? pair.Game == r.Game && File.Exists(pair.FilePath())
            : FilesPresent(r.GameDirectory, r.InputLanguage, r.OutputLanguage);

        /// <summary>
        /// Read each file to the end only after a failed load.
        /// Loading alone cannot distinguish truncation from a short pack.
        /// </summary>
        public static IReadOnlyList<string> UnreadableFiles(TranslationStackRequest r) =>
            new[] { r.InputLanguage, r.OutputLanguage }
                .Where(language => !string.IsNullOrEmpty(language)).Distinct()
                .Select(language => Path.Combine(r.GameDirectory, $"TextMap{language}.json"))
                .Where(path => r.ProtectionHelper.FileExists(path) && !ReadsWhole(r.ProtectionHelper, path)).ToList();

        /// <summary>
        /// Empty means the sources are sound. Null means automatic repair cannot help after a repeat or public map damage.
        /// A mirrored file sealed under a different key still needs to be fetched from its mirror.
        /// </summary>
        public static IReadOnlyList<UnreadablePack> PacksToRepair(TranslationStackRequest r)
        {
            var packs = new List<UnreadablePack>();
            foreach (string language in new[] { r.OutputLanguage }.Where(l => !string.IsNullOrEmpty(l)))
            {
                string file = r.ProtectionService.GetProtectedPath(Path.Combine(r.GameDirectory, $"TextMap{language}.json"));
                if (!File.Exists(file)) continue;
                try { using var whole = r.ProtectionService.OpenDecryptStream(file); }
                catch (Exception ex)
                {
                    if (CryptoFailure.IsCryptographic(ex)) packs.Add(new UnreadablePack(language, FileRepair.OtherKey));
                    else if (CryptoFailure.IsDamaged(ex) && !GameDataUpdateService.IsUpstreamMirrored(r.Game, language)
                             && DictionarySyncService.MayRepairDamage(r.Game, language))
                        packs.Add(new UnreadablePack(language, FileRepair.Damaged));
                    else return null;
                }
            }
            return packs;
        }

        private static bool ReadsWhole(FileProtectionHelper files, string path)
        {
            try
            {
                using var reader = new Utf8StreamJsonReader(files.OpenForReading(path));
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
                int depth = 1;
                bool hasText = false;
                while (depth > 0 && reader.Read())
                {
                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) depth++;
                    else if (reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray) depth--;
                    else hasText |= reader.TokenType == JsonTokenType.String;
                }
                return hasText && depth == 0;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"{Path.GetFileName(path)} cannot be read: {ex.GetType().Name}: {ex.Message}");
                return SafeFile.IsHeld(ex);   // held by another program: not known to be broken
            }
        }

        public static BuiltStack Build(TranslationStackRequest r)
        {
            var dictionary = BuildDictionary(r);
            return new BuiltStack { Dictionary = dictionary.Entries, Matcher = BuildMatcher(r, dictionary.Entries) };
        }

        /// <summary>
        /// Missing files yield an empty index.
        /// Decryption failures must propagate so the caller can repair the right pack.
        /// </summary>
        public static TranslationDictionary BuildDictionary(TranslationStackRequest r)
        {
            if (r.LocalPair != null)
            {
                if (!FilesPresent(r)) throw new LocalMapException(MapFailure.Storage);
                return new TranslationDictionary { Entries = r.LocalPair.Read(r.UserName, r.LocalPlayerName) };
            }
            if (!FilesPresent(r.GameDirectory, r.InputLanguage, r.OutputLanguage))
                return new TranslationDictionary();

            string gameDir = r.GameDirectory;
            string inputFilePath = $"{gameDir}\\TextMap{r.InputLanguage}.json";
            string outputFilePath = $"{gameDir}\\TextMap{r.OutputLanguage}.json";

            // A virus scanner or a sync tool often holds a file for a moment at the start.
            foreach (string language in new[] { r.InputLanguage, r.OutputLanguage })
            {
                if (string.IsNullOrEmpty(language)) continue;
                string plain = $"{gameDir}\\TextMap{language}.json";
                SafeFile.WaitUntilReadable(plain);
                SafeFile.WaitUntilReadable(r.ProtectionService.GetProtectedPath(plain));
            }

            r.ProtectionHelper.MigrateExistingFiles(gameDir, r.OutputLanguage);

            var jsonFilePath = Path.Combine(Path.GetDirectoryName(inputFilePath),
                $"{Path.GetFileNameWithoutExtension(inputFilePath)}_{Path.GetFileNameWithoutExtension(outputFilePath)}.json");
            if (r.Renew) r.ProtectionHelper.DeleteBothVariants(jsonFilePath);

            try
            {
                var entries = VoiceContentHelper.CreateVoiceContentDictionary(
                    inputFilePath, outputFilePath, r.UserName, r.DictionaryProgress,
                    r.ProtectionHelper, r.OutputLanguage);
                return new TranslationDictionary { Entries = entries };
            }
            catch (Exception ex)
            {
                throw new TranslationDictionaryException(ex);
            }
        }

        /// <summary>Rebuilding the matcher is faster than reading a persisted index.</summary>
        public static OptimizedMatcher BuildMatcher(TranslationStackRequest r, Dictionary<string, string> dictionary)
        {
            OptimizedMatcher matcher;
            if (r.LocalPair?.ExactOnly == true) matcher = new OptimizedMatcher(r.LocalPair, dictionary);
            else
            {
                var watch = Stopwatch.StartNew();
                using (RamDiag.TrackPeak("matcher build"))
                    matcher = new OptimizedMatcher(dictionary, r.InputLanguage, r.MatcherProgress,
                        threads: r.Live ? Math.Max(1, Environment.ProcessorCount / 4) : 0);
                Logger.Log.Info($"Built the search index over {matcher.EntryCount:N0} lines in {watch.ElapsedMilliseconds} ms.");
                RamDiag.LogCheckpoint("after matcher build");
            }
            matcher.NameStandIns = GameRegistry.NameStandIns(r.Game);
            return matcher;
        }

        // The dialogue graph names its lines by the English map, whatever language is read.
        internal static (string Pack, string Dialogue) FileStamps(TranslationStackRequest r)
        {
            string Stamp(params string[] names) => string.Join("|", names.Select(name => new FileInfo(Path.Combine(r.GameDirectory, name)))
                .Select(file => file.Exists ? $"{file.LastWriteTimeUtc.Ticks}:{file.Length}" : ""));
            return (Stamp($"TextMap{r.InputLanguage}.json", $"TextMap{r.OutputLanguage}.json", $"TextMap{r.OutputLanguage}.gisub"),
                Stamp("TextMapEN.json", "BundleMeta.gisub"));
        }
    }
}
