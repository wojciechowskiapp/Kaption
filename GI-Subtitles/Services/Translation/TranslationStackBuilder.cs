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
    /// <summary>What one build reads: the game's files, the language pair, and the services that open them.</summary>
    internal sealed class TranslationStackRequest
    {
        public string Game { get; init; }
        public string InputLanguage { get; init; }
        public string OutputLanguage { get; init; }
        public LocalSubtitlePair LocalPair { get; init; }
        public string Source => LocalPair?.Source ?? InputLanguage;
        public string Target => LocalPair?.Target ?? OutputLanguage;
        /// <summary>A second output language merges two packs into one dictionary; null or empty for one.</summary>
        public string OutputLanguage2 { get; init; }
        /// <summary>The player's name for {NICKNAME} in the pack (Traveler).</summary>
        public string UserName { get; init; }
        public string LocalPlayerName { get; init; }
        /// <summary>Throw the merged dictionary cache and the matcher index away first and read the plain pack again.</summary>
        public bool Renew { get; init; }
        /// <summary>The opt-in FST blob next to the GSMX index (<c>UseMatcherBlob</c>).</summary>
        public bool UseMatcherBlob { get; init; }
        /// <summary>
        /// A rebuild while subtitles run: no <c>AggressiveReclaim</c>. A compacting gen-2 pauses every managed thread,
        /// the reading loop included, whichever thread asks for it.
        /// </summary>
        public bool Live { get; init; }
        public FileProtectionHelper ProtectionHelper { get; init; }
        public IFileProtectionService ProtectionService { get; init; }
        public string GameDirectory { get; init; }
        public IProgress<(int percent, string message)> DictionaryProgress { get; init; }
        public IProgress<(int percent, string message)> MatcherProgress { get; init; }
    }

    /// <summary>The merged dictionary.</summary>
    internal sealed class TranslationDictionary
    {
        public Dictionary<string, string> Entries { get; init; } = new();
    }

    /// <summary>An installed pack that has to be downloaded again, and why.</summary>
    internal sealed record UnreadablePack(string Language, FileRepair Why);

    /// <summary>The pack could not be read; <see cref="Exception.InnerException"/> says why.</summary>
    internal sealed class TranslationDictionaryException : Exception
    {
        public TranslationDictionaryException(Exception inner) : base(inner?.Message, inner) { }
    }

    /// <summary>A dictionary and the matcher built on it (named apart from the benchmark harness's own TranslationStack): what the reading loop swaps in one step.</summary>
    internal sealed class BuiltStack
    {
        public Dictionary<string, string> Dictionary { get; init; }
        public OptimizedMatcher Matcher { get; init; }
    }

    /// <summary>The step that makes a built stack the running one. Pure, so the order and the context rule are tested without a window.</summary>
    internal static class TranslationStackSwap
    {
        /// <summary>
        /// Replaces the running dictionary and matcher together and returns the matcher that was running (the caller
        /// retires it). The dialogue context's hot cache holds Polish lines copied from the old dictionary and is
        /// tried before the matcher, so a context that stays (<paramref name="newContext"/> null: the graph did not
        /// change) forgets them, and a new one replaces it.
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

    /// <summary>
    /// Reads a game's pack into a dictionary and builds (or loads from its cache) the matcher on it. The one code path
    /// the start and the in-process reload share. It never touches a window, the running dictionary, matcher or
    /// dialogue context: it returns new objects, and the caller decides when they go live.
    /// </summary>
    internal static class TranslationStackBuilder
    {
        /// <summary>True when the input and output packs this pair needs are all in <paramref name="gameDirectory"/> (plain or protected).</summary>
        public static bool FilesPresent(string gameDirectory, string input, string output, string output2)
        {
            // Input is a plain TextMap from the public mirrors, output either plain (mirrored languages) or a protected
            // .gisub from the server (Polish): either file counts, as GameDataPaths.HasAnyTextMap has it.
            static bool Has(string dir, string language) =>
                File.Exists(Path.Combine(dir, $"TextMap{language}.gisub")) || File.Exists(Path.Combine(dir, $"TextMap{language}.json"));
            if (!Has(gameDirectory, input)) return false;
            if (!Has(gameDirectory, output)) return false;
            if (!string.IsNullOrEmpty(output2) && !Has(gameDirectory, output2)) return false;
            return true;
        }

        public static bool FilesPresent(TranslationStackRequest r) => r.LocalPair is { } pair
            ? pair.Game == r.Game && File.Exists(pair.FilePath())
            : FilesPresent(r.GameDirectory, r.InputLanguage, r.OutputLanguage, r.OutputLanguage2);

        /// <summary>
        /// The pair's files that are there and cannot be read to their end. It reads all of them, so only after a load
        /// that failed: the load itself does not say which file stopped it, and takes a cut-off one for a short one.
        /// </summary>
        public static IReadOnlyList<string> UnreadableFiles(TranslationStackRequest r) =>
            new[] { r.InputLanguage, r.OutputLanguage, r.OutputLanguage2 }
                .Where(language => !string.IsNullOrEmpty(language)).Distinct()
                .Select(language => Path.Combine(r.GameDirectory, $"TextMap{language}.json"))
                .Where(path => r.ProtectionHelper.FileExists(path) && !ReadsWhole(r.ProtectionHelper, path)).ToList();

        /// <summary>
        /// After a load that failed on an unreadable file: the packs to download again. Empty when the packs are fine
        /// (what was built from them is not), null when another download would not help: a broken pack that has
        /// already had its one repeat, or a broken one from a public mirror (the Start card's button fetches that one).
        /// A mirrored pack under another key is in the list, and the window asks the mirror for it.
        /// </summary>
        public static IReadOnlyList<UnreadablePack> PacksToRepair(TranslationStackRequest r)
        {
            var packs = new List<UnreadablePack>();
            foreach (string language in new[] { r.OutputLanguage, r.OutputLanguage2 }.Where(l => !string.IsNullOrEmpty(l)).Distinct())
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

        /// <summary>The dictionary, then the matcher. A dictionary that cannot be read throws (see <see cref="BuildDictionary"/>).</summary>
        public static BuiltStack Build(TranslationStackRequest r)
        {
            var dictionary = BuildDictionary(r);
            return new BuiltStack { Dictionary = dictionary.Entries, Matcher = BuildMatcher(r, dictionary.Entries) };
        }

        /// <summary>
        /// Reads the pack pair into a new dictionary. Files that are not there give an empty one (the matcher stage
        /// then builds an empty index, as the start always did). A pack that fails to decrypt throws: a
        /// <c>CryptographicException</c> means a cache written under another machine key.
        /// </summary>
        public static TranslationDictionary BuildDictionary(TranslationStackRequest r)
        {
            if (r.LocalPair != null)
            {
                if (!FilesPresent(r)) throw new LocalMapException(MapFailure.Storage);
                return new TranslationDictionary { Entries = r.LocalPair.Read(r.UserName, r.LocalPlayerName) };
            }
            if (!FilesPresent(r.GameDirectory, r.InputLanguage, r.OutputLanguage, r.OutputLanguage2))
                return new TranslationDictionary();

            string gameDir = r.GameDirectory;
            string inputFilePath = $"{gameDir}\\TextMap{r.InputLanguage}.json";
            string outputFilePath1 = $"{gameDir}\\TextMap{r.OutputLanguage}.json";

            // A virus scanner or a sync tool often holds a file for a moment at the start.
            foreach (string language in new[] { r.InputLanguage, r.OutputLanguage, r.OutputLanguage2 })
            {
                if (string.IsNullOrEmpty(language)) continue;
                string plain = $"{gameDir}\\TextMap{language}.json";
                SafeFile.WaitUntilReadable(plain);
                SafeFile.WaitUntilReadable(r.ProtectionService.GetProtectedPath(plain));
            }

            // Migrate existing plaintext files to the protected format (runs once, parallel).
            r.ProtectionHelper.MigrateExistingFiles(gameDir, r.OutputLanguage);

            string effectiveOutputPath = outputFilePath1;
            // Two outputs: a merged json so each key maps to two-language content.
            if (!string.IsNullOrEmpty(r.OutputLanguage2))
            {
                string outputFilePath2 = $"{gameDir}\\TextMap{r.OutputLanguage2}.json";
                try
                {
                    effectiveOutputPath = VoiceContentHelper.BuildMultiOutputJson(
                        inputFilePath, outputFilePath1, outputFilePath2, r.ProtectionHelper, r.OutputLanguage);
                }
                catch (Exception ex) { throw new TranslationDictionaryException(ex); }
            }

            var jsonFilePath = Path.Combine(Path.GetDirectoryName(inputFilePath),
                $"{Path.GetFileNameWithoutExtension(inputFilePath)}_{Path.GetFileNameWithoutExtension(effectiveOutputPath)}.json");
            // The serialized matcher index (GSMX, protected).
            string indexPath = Path.Combine(Path.GetDirectoryName(jsonFilePath),
                Path.GetFileNameWithoutExtension(jsonFilePath) + ".gsmx.gisub");

            if (r.Renew)
            {
                r.ProtectionHelper.DeleteBothVariants(jsonFilePath);
                // The serialized matcher index goes too, so it is rebuilt.
                try { if (File.Exists(indexPath)) File.Delete(indexPath); } catch { }
            }

            try
            {
                var entries = VoiceContentHelper.CreateVoiceContentDictionary(
                    inputFilePath, effectiveOutputPath, r.UserName, r.DictionaryProgress,
                    r.ProtectionHelper, r.OutputLanguage);
                return new TranslationDictionary { Entries = entries };
            }
            catch (Exception ex)
            {
                throw new TranslationDictionaryException(ex);
            }
        }

        /// <summary>
        /// The matcher on <paramref name="dictionary"/>: from the FST blob or the GSMX index when one is on disk and
        /// looks like this dictionary, else built from scratch (and saved for the next start).
        /// </summary>
        public static OptimizedMatcher BuildMatcher(TranslationStackRequest r, Dictionary<string, string> dictionary)
        {
            OptimizedMatcher matcher = LoadOrBuildMatcher(r, dictionary);
            matcher.NameStandIn = GameRegistry.PackNameToken(r.Game);
            return matcher;
        }

        private static OptimizedMatcher LoadOrBuildMatcher(TranslationStackRequest r, Dictionary<string, string> dictionary)
        {
            if (r.LocalPair?.ExactOnly == true) return new OptimizedMatcher(r.LocalPair, dictionary);
            // Resolve the serialized index paths (only when the pack is on disk).
            string matcherBase = null;
            if (r.LocalPair != null)
            {
                matcherBase = r.LocalPair.FilePath("");
            }
            else if (FilesPresent(r.GameDirectory, r.InputLanguage, r.OutputLanguage, r.OutputLanguage2))
            {
                string gameDir = r.GameDirectory;
                string inPath = $"{gameDir}\\TextMap{r.InputLanguage}.json";
                string outPath = $"{gameDir}\\TextMap{r.OutputLanguage}.json";
                string effectiveOut = outPath;
                if (!string.IsNullOrEmpty(r.OutputLanguage2))
                {
                    string outPath2 = $"{gameDir}\\TextMap{r.OutputLanguage2}.json";
                    effectiveOut = Path.Combine(Path.GetDirectoryName(inPath),
                        $"{Path.GetFileNameWithoutExtension(outPath)}_{Path.GetFileNameWithoutExtension(outPath2)}.json");
                }
                string cacheJsonPath = Path.Combine(Path.GetDirectoryName(inPath),
                    $"{Path.GetFileNameWithoutExtension(inPath)}_{Path.GetFileNameWithoutExtension(effectiveOut)}.json");
                matcherBase = Path.Combine(Path.GetDirectoryName(cacheJsonPath), Path.GetFileNameWithoutExtension(cacheJsonPath));
            }

            var protection = r.ProtectionService;
            var matcherProgress = r.MatcherProgress;
            string matcherIndexPath = matcherBase == null ? null : matcherBase + ".gsmx.gisub";
            OptimizedMatcher loaded = null;
#if KAPTION_KMX
            string matcherBlobPath = matcherBase == null ? null : matcherBase + ".kmx.gisub";
            bool useMatcherBlob = r.UseMatcherBlob;

            // UseMatcherBlob opt-in (default false): prefer the FST+ZSTD .kmx blob over the legacy GSMX cache. Fresh
            // install or flag flip with no blob yet falls through to GSMX, then to a full rebuild. Rebuild saves both
            // formats when the flag is on so the next launch hits the blob path. Any failure (mmap view, HMAC mismatch,
            // corrupt container) falls through silently to the GSMX path: users never see a hard block on the cache.
            if (useMatcherBlob && matcherBlobPath != null && File.Exists(matcherBlobPath))
            {
                bool isV3;
                try { isV3 = ProtectedFileFormatV3.HasV3Header(matcherBlobPath); }
                catch { isV3 = false; }

                if (isV3)
                {
                    try
                    {
                        matcherProgress?.Report((45, "Mapping FST matcher blob..."));
                        var sw = Stopwatch.StartNew();

                        // The matcher adopts the decryptor: it must NOT be wrapped in a `using`. The matcher's Dispose
                        // tears it down when the matcher is replaced.
                        var decryptor = protection.OpenMmapDecryptor(matcherBlobPath);
                        OptimizedMatcher blobMatcher;
                        try
                        {
                            blobMatcher = OptimizedMatcher.LoadFromMmap(decryptor, r.InputLanguage, matcherProgress);
                        }
                        catch
                        {
                            // LoadFromMmap's own error path disposes the decryptor; defensive Dispose in case a
                            // future refactor misses that contract.
                            try { decryptor.Dispose(); } catch { /* best-effort */ }
                            throw;
                        }
                        sw.Stop();

                        int blobCount = blobMatcher.EntryCount;
                        int dictCount = dictionary?.Count ?? 0;
                        bool blobSane = dictCount == 0 || blobCount >= dictCount / 2;
                        if (!blobSane)
                        {
                            Logger.Log.Warn(
                                $"Matcher blob (mmap/v3) rejected: {blobCount:N0} entries vs live dict " +
                                $"{dictCount:N0}. Deleting and falling back to GSMX/rebuild.");
                            try { blobMatcher.Dispose(); } catch { /* best-effort */ }
                            try { File.Delete(matcherBlobPath); } catch { /* best-effort */ }
                        }
                        else
                        {
                            Logger.Log.Info(
                                $"Mapped matcher from v3 FST blob in {sw.ElapsedMilliseconds}ms " +
                                $"({blobCount:N0} entries, mmap-backed).");
                            loaded = blobMatcher;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Log.Warn($"v3 mmap blob load failed, falling back to GSMX/rebuild: {ex.Message}");
                    }
                }
                else
                {
                    // Legacy v2 blob: load the old way (materialises Entry[]) and rewrite it as v3 so the NEXT launch
                    // can mmap.
                    try
                    {
                        matcherProgress?.Report((45, "Loading FST matcher blob (v2)..."));
                        var sw = Stopwatch.StartNew();
                        OptimizedMatcher blobMatcher;
                        using (var decryptedBlob = protection.OpenDecryptStream(matcherBlobPath))
                        {
                            blobMatcher = OptimizedMatcher.LoadFromBlob(decryptedBlob, r.InputLanguage, matcherProgress);
                        }
                        sw.Stop();

                        int blobCount = blobMatcher.EntryCount;
                        int dictCount = dictionary?.Count ?? 0;
                        bool blobSane = dictCount == 0 || blobCount >= dictCount / 2;
                        if (!blobSane)
                        {
                            Logger.Log.Warn(
                                $"Matcher blob (v2) rejected: {blobCount:N0} entries vs live dict {dictCount:N0}. " +
                                $"Deleting and falling back to GSMX/rebuild.");
                            try { blobMatcher.Dispose(); } catch { /* best-effort */ }
                            try { File.Delete(matcherBlobPath); } catch { /* best-effort */ }
                        }
                        else
                        {
                            Logger.Log.Info(
                                $"Loaded matcher from v2 FST blob in {sw.ElapsedMilliseconds}ms " +
                                $"({blobCount:N0} entries). Will migrate to v3 on save.");
                            loaded = blobMatcher;
                            // Best effort, from the corpus just loaded (cheaper than re-reading the v2 blob).
                            TryMigrateMatcherBlobToV3(protection, matcherBlobPath, blobMatcher, r.Game, r.OutputLanguage);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Log.Warn($"v2 FST blob load failed, falling back to GSMX/rebuild: {ex.Message}");
                    }
                }
            }

#endif
            // Standard packages always use GSMX, including when a previous build
            // left UseMatcherBlob enabled and an experimental cache on disk.
            if (loaded == null && matcherIndexPath != null && File.Exists(matcherIndexPath))
            {
                try
                {
                    matcherProgress?.Report((50, "Loading pre-built search index..."));
                    var sw = Stopwatch.StartNew();

                    // A cached index built against an earlier, possibly empty dictionary carries the old entry count.
                    // Dramatically smaller than the dictionary just loaded means stale: throw it away and rebuild (an
                    // empty cache against a 488k dictionary would make every lookup return "" and show no
                    // translation). The 50% floor is generous on purpose. The count stands at the head of the file, so
                    // a stale index is refused before it takes memory next to the build that follows.
                    int dictCount = dictionary?.Count ?? 0;
                    OptimizedMatcher newMatcher;
                    // Streaming decrypt: CryptoStream over the FileStream, no intermediate byte[]. The service already
                    // verified the HMAC, so any bytes we see here are authentic.
                    using (var decryptedStream = protection.OpenDecryptStream(matcherIndexPath))
                    {
                        // The dictionary lives all session; reusing its strings drops the matcher's copy.
                        newMatcher = OptimizedMatcher.DeserializeFromStream(
                            decryptedStream, matcherProgress, shareStringsWith: dictionary, minEntries: dictCount / 2);
                    }
                    sw.Stop();

                    if (newMatcher == null)
                    {
                        Logger.Log.Warn(
                            $"Matcher cache rejected: fewer entries than half of the {dictCount:N0} in live dict. " +
                            $"Cache is stale; deleting and rebuilding from scratch.");
                        try { File.Delete(matcherIndexPath); } catch { /* best-effort */ }
                    }
                    else
                    {
                        Logger.Log.Info(
                            $"Loaded serialized matcher index in {sw.ElapsedMilliseconds}ms " +
                            $"({newMatcher.EntryCount:N0} entries — matches live dict {dictCount:N0}).");
                        loaded = newMatcher;
                        if (!r.Live) RamDiag.AggressiveReclaim("GSMX matcher loaded");

#if KAPTION_KMX
                        // GSMX → v3 .kmx.gisub upgrade: with UseMatcherBlob on and only a GSMX cache on disk the mmap
                        // path never triggers, so write the blob now for the next launch. Harmless when it fails.
                        if (useMatcherBlob && matcherBlobPath != null && !File.Exists(matcherBlobPath))
                        {
                            try
                            {
                                Logger.Log.Info("UseMatcherBlob=true and no .kmx.gisub found — writing v3 blob from the GSMX cache for next-launch mmap path.");
                                TryWriteMatcherBlobV3(protection, matcherBlobPath, newMatcher, r.Game, r.Target);
                            }
                            catch (Exception ex)
                            {
                                Logger.Log.Warn($"Opportunistic GSMX → v3 blob upgrade failed (non-fatal): {ex.Message}");
                            }
                        }
#endif
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"Failed to load serialized matcher index, rebuilding: {ex.Message}");
                }
            }

            if (loaded != null) return loaded;

            var buildWatch = Stopwatch.StartNew();
            OptimizedMatcher built;
            using (RamDiag.TrackPeak("matcher build"))
                built = new OptimizedMatcher(dictionary, r.InputLanguage, matcherProgress);
            buildWatch.Stop();
            Logger.Log.Info($"Built matcher from scratch in {buildWatch.ElapsedMilliseconds}ms");
            RamDiag.LogCheckpoint("after matcher build");

            if (matcherIndexPath != null) SaveIndex(protection, built, matcherIndexPath);

#if KAPTION_KMX
            // The FST+ZSTD .kmx blob too when the opt-in flag is set: the v3 AES-CTR container the mmap hot path
            // needs, written beside the GSMX cache so flipping the flag either way has a valid load target.
            if (useMatcherBlob && matcherBlobPath != null)
                TryWriteMatcherBlobV3(protection, matcherBlobPath, built, r.Game, r.Target);
#endif

            // The build and the save leave several times the index behind. The second collection hands the emptied memory
            // back to Windows; a forced one kept up to 1.4 GB of it here (ZZZ).
            if (!r.Live && matcherIndexPath != null)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                RamDiag.LogCheckpoint("matcher built, cleaned up");
            }
            return built;
        }

        /// <summary>
        /// Writes the index for the next launch straight into the encrypted file, never holding it in memory: that came on
        /// top of the finished index and was the highest point of the whole start. Only <c>Complete</c> puts the new file
        /// in the old one's place. A method of its own, never inlined: a frame that is still running would keep its
        /// buffers through the clean-up that follows.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SaveIndex(IFileProtectionService protection, OptimizedMatcher matcher, string path)
        {
            try
            {
                using (RamDiag.TrackPeak("matcher index save"))
                using (var file = protection.OpenEncryptStream(path))
                {
                    matcher.SerializeToStream(file);
                    file.Complete();
                }
                long sizeKb = new FileInfo(path).Length / 1024;
                Logger.Log.Info($"Saved serialized matcher index ({sizeKb:N0} KB)");
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Failed to save serialized matcher index: {ex.Message}");
            }
        }

#if KAPTION_KMX
        /// <summary>
        /// Serialises <paramref name="matcher"/> as a plaintext KMX blob, then wraps it in the v3 AES-CTR container at
        /// <paramref name="targetPath"/>. Catches everything: the GSMX save still runs in the same rebuild, so a
        /// dropped v3 write only means the next launch loads through GSMX instead of mmap.
        /// </summary>
        internal static void TryWriteMatcherBlobV3(IFileProtectionService protection, string targetPath,
            OptimizedMatcher matcher, string game, string language)
        {
            if (string.IsNullOrEmpty(targetPath) || matcher == null) return;

            try
            {
                var meta = new MatcherBlobSchema.MatcherMeta
                {
                    FormatVersion = 1,
                    EntryCount = (uint)matcher.EntryCount,
                    AvgKeyLength = 0,
                    CreatedUtcTicks = DateTime.UtcNow.Ticks,
                    CorpusVersion = string.Empty,
                    Game = game ?? string.Empty,
                    Language = language ?? string.Empty,
                };

                // MatcherBlobWriter needs a seekable stream (it back-patches the header) and the v3 encryptor a known
                // plaintext length, so the blob is built in a MemoryStream and streamed into EncryptStreamToV3: no
                // second ciphertext copy.
                using (var ms = new MemoryStream())
                {
                    matcher.Save(ms, meta);
                    long plaintextLen = ms.Length;
                    ms.Position = 0;
                    protection.EncryptStreamToV3(ms, plaintextLen, targetPath);
                }

                long sizeKb = new FileInfo(targetPath).Length / 1024;
                Logger.Log.Info($"Saved FST matcher blob v3 ({sizeKb:N0} KB) — {targetPath}");
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Failed to save v3 FST matcher blob: {ex.Message}");
            }
        }

        /// <summary>Rewrites a v2 .kmx.gisub as v3 so the next launch can memory-map it. Best effort.</summary>
        private static void TryMigrateMatcherBlobToV3(IFileProtectionService protection, string path,
            OptimizedMatcher matcher, string game, string language)
        {
            if (string.IsNullOrEmpty(path) || matcher == null) return;
            try
            {
                Logger.Log.Info($"Migrating matcher blob v2→v3: {path}");
                TryWriteMatcherBlobV3(protection, path, matcher, game, language);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Matcher blob v2→v3 migration failed (will retry on next rebuild): {ex.Message}");
            }
        }
#endif
    }
}
