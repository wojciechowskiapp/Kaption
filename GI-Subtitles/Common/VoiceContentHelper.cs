using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GI_Subtitles.Services.Security;

namespace GI_Subtitles.Common
{
    public static partial class VoiceContentHelper
    {
        // Reuse generated patterns across roughly 500,000 TextMap entries.
        // GeneratedRegex already compiles them.

        [GeneratedRegex(@"\{.*?\}", RegexOptions.CultureInvariant)]
        private static partial Regex BracedPlaceholderRegex();

        // HoYo uses unbreak tags as soft-break markers.
        [GeneratedRegex(@"</?unbreak>", RegexOptions.CultureInvariant)]
        private static partial Regex UnbreakTagRegex();

        [GeneratedRegex(@"<color=.*?>(.*?)</color>", RegexOptions.CultureInvariant)]
        private static partial Regex ColorTagRegex();

        // Game variants use {F#text} and {M#text}.
        [GeneratedRegex(@"\{([FM]#.*?)}", RegexOptions.CultureInvariant)]
        private static partial Regex GenderMarkerRegex();

        // Bump for incompatible cache changes. v2 stores real newlines
        // so subtitles never display a literal \n.
        private const string CacheVersion = "v2";

        // An update replaces a game's files one after another within seconds, and one read of both takes about as long.
        private const int MaxReadsDuringUpdate = 5;

        private static string BuildCachePath(string inputFilePath, string outputFilePath)
        {
            var dir = Path.GetDirectoryName(inputFilePath);
            var baseName = $"{Path.GetFileNameWithoutExtension(inputFilePath)}_{Path.GetFileNameWithoutExtension(outputFilePath)}";
            return Path.Combine(dir, $"{baseName}.{CacheVersion}.json");
        }

        private static void CleanupLegacyCache(string inputFilePath, string outputFilePath)
        {
            try
            {
                var dir = Path.GetDirectoryName(inputFilePath);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                var baseName = $"{Path.GetFileNameWithoutExtension(inputFilePath)}_{Path.GetFileNameWithoutExtension(outputFilePath)}";

                foreach (var legacy in new[] {
                    Path.Combine(dir, $"{baseName}.json"),
                    Path.Combine(dir, $"{baseName}.gisub")
                })
                {
                    if (File.Exists(legacy))
                    {
                        try
                        {
                            File.Delete(legacy);
                            Logger.Log.Info($"Removed legacy cache: {Path.GetFileName(legacy)}");
                        }
                        catch (Exception ex)
                        {
                            Logger.Log.Warn($"Could not delete legacy cache {legacy}: {ex.Message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Legacy cache cleanup failed: {ex.Message}");
            }
        }

        public static Dictionary<string, string> CreateVoiceContentDictionary(string inputFilePath, string outputFilePath, string userName)
        {
            return CreateVoiceContentDictionary(inputFilePath, outputFilePath, userName, null);
        }

        // Published packs already map English to translations. Only {NICKNAME} depends on the player.
        // Stream the roughly 80 MB pack to avoid a 250 MB JSON object tree.
        private static Dictionary<string, string> LoadPreMergedDictionary(
            string outputPath,
            string resolvedPath,
            FileProtectionHelper protectionHelper,
            string userName,
            IProgress<(int percent, string message)> progress)
        {
            progress?.Report((10, "Loading translation pack..."));

            // Star Rail mixes plain strings and wrapped values.
            // Rejecting a wrapper forces a full TextMap join.
            Dictionary<string, string> raw;
            using (var stream = protectionHelper.OpenForReading(outputPath))
            {
                raw = ReadFlatStringDictionaryFromJson(
                    stream,
                    flattenWrappedObjects: true,
                    entryCapacityHint: (int)Math.Min(stream.Length / 180, 1_000_000)); // Genshin averages 180 bytes per entry
            }

            if (raw == null || raw.Count == 0)
            {
                Logger.Log.Warn("LoadPreMergedDictionary: empty dict on disk.");
                return null;
            }

            // Sample up to 2,000 keys because merged packs can start with about 20 numeric UI labels.
            // Only 107 of roughly 488,000 merged keys were numeric, while ID maps contain only digits.
            int sampled = 0;
            bool foundNonNumeric = false;
            foreach (var k in raw.Keys)
            {
                if (sampled >= 2000) break;
                sampled++;
                if (!IsAllDigits(k))
                {
                    foundNonNumeric = true;
                    break;
                }
            }
            if (!foundNonNumeric && sampled >= 20)
            {
                Logger.Log.Info(
                    $"LoadPreMergedDictionary: {sampled} consecutive numeric keys at start of " +
                    $"{Path.GetFileName(resolvedPath)} — assuming legacy ID-keyed pack, caller will merge.");
                return null;
            }

            progress?.Report((30, $"Applying substitutions to {raw.Count:N0} entries..."));

            foreach (string key in raw.Where(line => line.Value?.Contains("{NICKNAME}") == true).Select(line => line.Key).ToList())
                raw[key] = raw[key].Replace("{NICKNAME}", userName ?? "Traveler");
            return raw;
        }

        // Star Rail uses unsigned 64-bit hashes that can exceed Int64.MaxValue.
        private static bool IsAllDigits(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
                if (s[i] < '0' || s[i] > '9') return false;
            return true;
        }

        // Skip unsupported entries. Some TextMaps wrap strings under value, text or str.
        private static Dictionary<string, string> ReadFlatStringDictionaryFromJson(
            Stream stream,
            bool flattenWrappedObjects,
            int entryCapacityHint)
        {
            var result = entryCapacityHint > 0
                ? new Dictionary<string, string>(entryCapacityHint, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);

            // 64 KiB fits typical TextMap values without allocating on the large object heap.
            const int initialBufferSize = 64 * 1024;
            var pool = ArrayPool<byte>.Shared;
            byte[] buffer = pool.Rent(initialBufferSize);
            int bytesInBuffer = 0;

            // Community edits can include comments and trailing commas.
            var readerOptions = new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            };

            JsonReaderState readerState = new JsonReaderState(readerOptions);
            bool isFinalBlock = false;

            // A refill can split a key from its value.
            // Phases 0, 1 and 2 expect the object, a key or the pending value.
            int phase = 0;
            string pendingKey = null;

            try
            {
                while (true)
                {
                    if (!isFinalBlock)
                    {
                        // A full buffer after compaction means one token needs more space.
                        if (bytesInBuffer >= buffer.Length)
                        {
                            int newSize = buffer.Length * 2;
                            byte[] bigger = pool.Rent(newSize);
                            Buffer.BlockCopy(buffer, 0, bigger, 0, bytesInBuffer);
                            pool.Return(buffer);
                            buffer = bigger;
                        }

                        int read = FillBuffer(stream, buffer, bytesInBuffer);
                        if (read == 0)
                        {
                            isFinalBlock = true;
                        }
                        else
                        {
                            bytesInBuffer += read;
                        }
                    }

                    var reader = new Utf8JsonReader(
                        new ReadOnlySpan<byte>(buffer, 0, bytesInBuffer),
                        isFinalBlock,
                        readerState);

                    bool done = false;
                    bool malformedFinalTail = false;

                    JsonReaderState rewindState = reader.CurrentState;
                    long rewindConsumed = reader.BytesConsumed;
                    int rewindPhase = phase;
                    string rewindPendingKey = pendingKey;
                    bool rewindRequested = false;

                    try
                    {
                        while (true)
                        {
                            // Save the position before Read so a wrapper split across
                            // buffers can be retried from its start.
                            var preReadState = reader.CurrentState;
                            long preReadConsumed = reader.BytesConsumed;
                            int preReadPhase = phase;
                            string preReadPendingKey = pendingKey;

                            if (!reader.Read()) break;

                            if (phase == 0)
                            {
                                if (reader.TokenType != JsonTokenType.StartObject)
                                {
                                    return result;
                                }
                                phase = 1;
                            }
                            else if (phase == 1)
                            {
                                if (reader.TokenType == JsonTokenType.EndObject)
                                {
                                    done = true;
                                }
                                else if (reader.TokenType == JsonTokenType.PropertyName)
                                {
                                    pendingKey = reader.GetString();
                                    phase = 2;
                                }
                            }
                            else // phase == 2
                            {
                                string extracted = null;
                                if (reader.TokenType == JsonTokenType.String)
                                {
                                    extracted = reader.GetString();
                                }
                                else if (reader.TokenType == JsonTokenType.StartObject && flattenWrappedObjects)
                                {
                                    // Probe a copy so an incomplete wrapper cannot advance the reader.
                                    var probe = reader;
                                    if (!probe.TrySkip())
                                    {
                                        rewindState = preReadState;
                                        rewindConsumed = preReadConsumed;
                                        rewindPhase = preReadPhase;
                                        rewindPendingKey = preReadPendingKey;
                                        rewindRequested = true;
                                        break;
                                    }
                                    extracted = ReadFlattenedWrappedObject(ref reader);
                                }
                                else if (reader.TokenType == JsonTokenType.StartObject ||
                                         reader.TokenType == JsonTokenType.StartArray)
                                {
                                    if (!reader.TrySkip())
                                    {
                                        rewindState = preReadState;
                                        rewindConsumed = preReadConsumed;
                                        rewindPhase = preReadPhase;
                                        rewindPendingKey = preReadPendingKey;
                                        rewindRequested = true;
                                        break;
                                    }
                                }

                                if (extracted != null && pendingKey != null)
                                {
                                    result[pendingKey] = extracted;
                                }
                                pendingKey = null;
                                phase = 1;
                            }

                            if (done) break;
                        }
                    }
                    catch (System.Text.Json.JsonException) when (isFinalBlock)
                    {
                        malformedFinalTail = true;
                    }

                    if (done || malformedFinalTail) break;

                    JsonReaderState nextState;
                    long consumed;
                    if (rewindRequested)
                    {
                        nextState = rewindState;
                        consumed = rewindConsumed;
                        phase = rewindPhase;
                        pendingKey = rewindPendingKey;
                    }
                    else
                    {
                        nextState = reader.CurrentState;
                        consumed = reader.BytesConsumed;
                    }
                    readerState = nextState;

                    if (consumed < bytesInBuffer)
                    {
                        int remaining = bytesInBuffer - (int)consumed;
                        Buffer.BlockCopy(buffer, (int)consumed, buffer, 0, remaining);
                        bytesInBuffer = remaining;
                    }
                    else
                    {
                        bytesInBuffer = 0;
                    }

                    if (isFinalBlock)
                    {
                        // Keep complete entries even if the tail is truncated.
                        break;
                    }
                }
            }
            finally
            {
                pool.Return(buffer);
            }

            return result;
        }

        private static string ReadFlattenedWrappedObject(ref Utf8JsonReader reader)
        {
            // The probe guarantees the wrapper fits.
            // Skip still requires a final block, so use TrySkip here.
            string picked = null;
            bool havePick = false;
            int depth = 1;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    depth--;
                    if (depth == 0) break;
                    continue;
                }
                if (reader.TokenType == JsonTokenType.StartObject ||
                    reader.TokenType == JsonTokenType.StartArray)
                {
                    reader.TrySkip();
                    continue;
                }
                if (reader.TokenType == JsonTokenType.PropertyName && depth == 1)
                {
                    // Compare UTF-8 bytes to avoid allocating a string per property.
                    bool isValue = reader.ValueTextEquals("value");
                    bool isText = !isValue && reader.ValueTextEquals("text");
                    bool isStr = !isValue && !isText && reader.ValueTextEquals("str");

                    if (!reader.Read()) break;

                    if ((isValue || isText || isStr) && reader.TokenType == JsonTokenType.String)
                    {
                        // The value field takes precedence over aliases.
                        if (isValue)
                        {
                            picked = reader.GetString();
                            havePick = true;
                        }
                        else if (!havePick)
                        {
                            picked = reader.GetString();
                            havePick = true;
                        }
                    }
                    else if (reader.TokenType == JsonTokenType.StartObject ||
                             reader.TokenType == JsonTokenType.StartArray)
                    {
                        reader.TrySkip();
                    }
                }
            }

            return picked;
        }

        private static int FillBuffer(Stream stream, byte[] buffer, int offset)
        {
            int toRead = buffer.Length - offset;
            if (toRead <= 0) return 0;
            return stream.Read(buffer, offset, toRead);
        }

        // Stream directly to avoid a second copy of the dictionary as a single string.
        private static void WriteFlatStringDictionaryToJsonFile(
            string path,
            Dictionary<string, string> dict)
        {
            if (string.IsNullOrEmpty(path))
            {
                throw new ArgumentException("Path is null or empty.", nameof(path));
            }
            if (dict == null)
            {
                throw new ArgumentNullException(nameof(dict));
            }

            FileStream stream = null;
            Utf8JsonWriter writer = null;
            try
            {
                stream = new FileStream(
                    path, FileMode.Create, FileAccess.Write, FileShare.None,
                    bufferSize: 64 * 1024, useAsync: false);

                writer = new Utf8JsonWriter(stream, new JsonWriterOptions
                {
                    Indented = true,
                });

                writer.WriteStartObject();
                foreach (var kv in dict)
                {
                    writer.WriteString(kv.Key, kv.Value ?? string.Empty);
                }
                writer.WriteEndObject();
                writer.Flush();
            }
            catch (IOException ioex)
            {
                throw new IOException($"I/O error while writing '{path}': {ioex.Message}", ioex);
            }
            finally
            {
                writer?.Dispose();
                stream?.Dispose();
            }
        }

        // Loading owns the first 50% of progress. The caller reports the rest.
        public static Dictionary<string, string> CreateVoiceContentDictionary(
            string inputFilePath, string outputFilePath, string userName,
            IProgress<(int percent, string message)> progress,
            FileProtectionHelper protectionHelper = null, string outputLanguage = null)
        {
            if (protectionHelper != null)
            {
                try
                {
                    var (resolvedOutput, _) = protectionHelper.ResolveFile(outputFilePath);
                    if (resolvedOutput != null &&
                        resolvedOutput.EndsWith(".gisub", StringComparison.OrdinalIgnoreCase))
                    {
                        var preMerged = LoadPreMergedDictionary(
                            outputFilePath, resolvedOutput, protectionHelper, userName, progress);
                        if (preMerged != null && preMerged.Count > 0)
                        {
                            progress?.Report((50, $"Pre-merged dictionary loaded: {preMerged.Count:N0} entries"));
                            return preMerged;
                        }
                        // Custom encrypted packs may still use hash IDs.
                        Logger.Log.Warn("Pre-merged load returned empty — falling back to ID-join path.");
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log.Warn($"Pre-merged dictionary load failed, falling back to legacy merge: {ex.Message}");
                }
            }

            var jsonFilePath = BuildCachePath(inputFilePath, outputFilePath);
            string cacheFile = protectionHelper != null ? protectionHelper.ResolveFile(jsonFilePath).Item1 : File.Exists(jsonFilePath) ? jsonFilePath : null;
            (DateTime Input, DateTime Output) Written() => (File.GetLastWriteTimeUtc(inputFilePath),
                File.GetLastWriteTimeUtc(protectionHelper?.ResolveFile(outputFilePath).Item1 ?? outputFilePath));
            var read = Written();

            // An update cannot delete a joined file that is being read. Older than its sources, it holds their old text.
            bool cacheExists = cacheFile != null && File.GetLastWriteTimeUtc(cacheFile) is var joined && joined >= read.Input && joined >= read.Output;
            if (!cacheExists)
            {
                CleanupLegacyCache(inputFilePath, outputFilePath);
            }

            if (cacheExists)
            {
                try
                {
                    progress?.Report((5, "Loading cached dictionary..."));

                    if (protectionHelper != null)
                    {
                        var dict = protectionHelper.LoadDictionary(jsonFilePath, progress, 5, 50);
                        if (dict != null)
                        {
                            progress?.Report((50, $"Dictionary loaded: {dict.Count:N0} entries"));
                            return dict;
                        }
                    }
                    else
                    {
                        Dictionary<string, string> dict;
                        using (var stream = File.OpenRead(jsonFilePath))
                        {
                            long fileSize = stream.Length;
                            dict = ReadFlatStringDictionaryFromJson(
                                stream,
                                flattenWrappedObjects: false,
                                entryCapacityHint: 0);
                            // Cached parsing has no intermediate progress events.
                            if (dict.Count > 0)
                            {
                                progress?.Report((25, $"Loading dictionary... {dict.Count:N0} entries"));
                            }
                        }
                        progress?.Report((50, $"Dictionary loaded: {dict.Count:N0} entries"));
                        return dict;
                    }
                }
                catch (Exception ex)
                {
                    // An update may have deleted it a moment ago. The sources below decide whether subtitles load.
                    Logger.Log.Warn($"The joined dictionary could not be read and is joined again: {ex.Message}");
                }
            }

            Dictionary<string, string> chsData, enData;
            for (int reads = 1; ; reads++)
            {
                read = Written();

                progress?.Report((5, "Loading input language..."));
                using (var inStream = File.OpenRead(inputFilePath))
                    chsData = ReadFlatStringDictionaryFromJson(inStream, flattenWrappedObjects: true, entryCapacityHint: 0);

                progress?.Report((20, "Loading output language..."));

                // Output file may be encrypted (custom language TextMap).
                using (var outStream = protectionHelper?.OpenForReading(outputFilePath) ?? File.OpenRead(outputFilePath))
                    enData = ReadFlatStringDictionaryFromJson(outStream, flattenWrappedObjects: true, entryCapacityHint: 0);

                // An update can replace the files between the two reads, and an id means another line in the next version.
                if (Written() == read) break;
                if (reads == MaxReadsDuringUpdate) throw new IOException("The game's text files keep changing while they are read.");
            }

            progress?.Report((35, "Building dictionary..."));
            var voiceContentDict2 = new Dictionary<string, string>();
            int total = chsData.Count;
            int processed = 0;

            foreach (var chsItem in chsData)
            {
                if (enData.TryGetValue(chsItem.Key, out var enVoiceContent))
                {
                    string temp = chsItem.Value;
                    temp = BracedPlaceholderRegex().Replace(temp, "");
                    temp = ColorTagRegex().Replace(temp, "$1");
                    enVoiceContent = ProcessGender(enVoiceContent);
                    enVoiceContent = ColorTagRegex().Replace(enVoiceContent, "$1");
                    enVoiceContent = enVoiceContent.Replace("{NICKNAME}", userName).Replace("#", "");
                    enVoiceContent = BracedPlaceholderRegex().Replace(enVoiceContent, "");
                    temp = UnbreakTagRegex().Replace(temp, "").Replace("#", "").Replace("\\n", "");
                    enVoiceContent = UnbreakTagRegex().Replace(enVoiceContent, "");
                    // Decode line breaks once to avoid a replacement on every 200 ms display tick.
                    enVoiceContent = enVoiceContent.Replace("\\n", "\n");
                    voiceContentDict2[temp] = enVoiceContent;
                }
                processed++;
                if (processed % 10000 == 0)
                {
                    int pct = (int)(35 + (processed * 15.0 / total));
                    progress?.Report((pct, $"Processing entries... {processed:N0}/{total:N0}"));
                }
            }

            progress?.Report((48, "Saving cache..."));

            // Save cache: encrypted if custom language, plain if public
            try
            {
                if (protectionHelper != null && !string.IsNullOrEmpty(outputLanguage))
                {
                    protectionHelper.SaveDictionary(voiceContentDict2, jsonFilePath, outputLanguage);
                }
                else
                {
                    WriteFlatStringDictionaryToJsonFile(jsonFilePath, voiceContentDict2);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The outdated file may still be held open. The next load joins the maps again.
                Logger.Log.Warn($"The joined dictionary was not saved: {ex.Message}");
            }
            if (Written() != read) // joined from files that are gone: the next load must join the new ones
            {
                if (protectionHelper != null) protectionHelper.DeleteBothVariants(jsonFilePath);
                else File.Delete(jsonFilePath);
            }

            progress?.Report((50, $"Dictionary built: {voiceContentDict2.Count:N0} entries"));
            return voiceContentDict2;
        }

        static string ProcessGender(string input)
        {
            var matches = GenderMarkerRegex().Matches(input);
            if (matches.Count >= 1)
            {
                foreach (Match match in matches)
                {
                    if (match.Groups[1].Value.StartsWith("F#"))
                    {
                        string replacement = match.Groups[1].Value.Substring(2);
                        input = input.Replace(match.Value, replacement);
                    }
                    else
                    {
                        input = input.Replace(match.Value, "");
                    }
                }
            }

            return input;
        }

        // The caller owns the stream. Capacity hints of 100,000–500,000
        // entries reduce rehashing on large TextMaps.
        internal static Dictionary<string, string> StreamFlatJsonDictionary(
            Stream utf8Json,
            bool flattenWrappedObjects,
            int entryCapacityHint = 0) =>
            ReadFlatStringDictionaryFromJson(utf8Json, flattenWrappedObjects, entryCapacityHint);

        internal static Dictionary<string, string> Test_StreamFlatJsonDictionary(
            Stream utf8Json,
            bool flattenWrappedObjects) =>
            ReadFlatStringDictionaryFromJson(utf8Json, flattenWrappedObjects, 0);

    }
}
