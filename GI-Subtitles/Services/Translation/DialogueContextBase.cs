using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Security;
using GI_Subtitles.Services.Translation.Strategies;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>
    /// Game-specific strategies resolve graph edges, speaker names and quest labels.
    /// </summary>
    public abstract class DialogueContextBase : IGameDialogueContext, IDialogueGraphAccessor
    {
        // Game IDs can exceed Int32.MaxValue.

        private Dictionary<long, DialogNode> _dialogGraph;
        // Index both raw dialogue and cleaned pack keys because gender
        // branches, colour tags and placeholders differ.
        private LineNodes _textToDialogIds;
        private Dictionary<string, (ulong Hash, string Name)> _npcNames;
        private Dictionary<long, TalkNode> _talkIndex;
        private Dictionary<string, string> _textMapEN;

        // Idle talk can come from any of the speaker's lines.
        private Dictionary<string, List<long>> _npcToDialogIds;

        // A name detected before the dialogue can identify several roles to preload.
        private Dictionary<string, List<string>> _npcNameToRoleIds;

        // A pack key consisting only of a speaker's name is not a spoken line.
        private HashSet<string> _speakerNames;

        private Dictionary<long, QuestInfoEntry> _questInfo;

        private readonly HashSet<string> _loadedNpcs = new HashSet<string>();

        private long _activeDialogId;
        private long[] _immediateNextIds = Array.Empty<long>();

        // Prefer immediate successors over the speaker's broader set of possible lines.
        private readonly Dictionary<string, HotCacheEntry> _chainCache;
        private readonly Dictionary<string, HotCacheEntry> _npcCache;
        private readonly List<string> _contextHistory;
        private const int MAX_CONTEXT_HISTORY = 10;
        private const int MAX_CHAIN_CACHE = 50;
        // A typical conversation needs 200–1,000 entries. Without a fade-out, long sessions retained 50–200 MB of strings.
        // Predictions are cheap to rebuild after a flush.
        private const int MAX_NPC_CACHE = 3000;

        // Paimon alone has 13,206 lines.
        // Reserve room above the preload limit so learning a new line cannot flush the cache.
        private const int MAX_LEARNED_LINES = 500;

        // Keep recent nodes across fades to identify the quest just played.
        private readonly (ArraySegment<long> Nodes, DateTime AtUtc)[] _trail = new (ArraySegment<long>, DateTime)[64];
        private int _trailNext;
        internal static readonly TimeSpan QuestPlayedFor = TimeSpan.FromMinutes(60);

        // Nodes shared across quests cannot establish a quest title.
        private readonly HashSet<long> _nodesOfManyQuests = new HashSet<long>();

        private readonly object _lock = new object();

        private readonly INextNodeResolver _nextResolver;
        private readonly IQuestBannerFormatter _questFmt;
        private readonly INpcNameNormalizer _nameNorm;
        private readonly INpcRoleDisambiguator _disambig;

        /// <summary>
        /// IsLoaded allows matching after preparation.
        /// IsFullyLoaded means the graph is actually in memory.
        /// </summary>
        public volatile bool IsLoaded;

        bool IGameDialogueContext.IsLoaded => IsLoaded;

        private volatile DialoguePrepareFailure _lastPrepareFailure;

        public DialoguePrepareFailure LastPrepareFailure => _lastPrepareFailure;

        private volatile bool _isFullyLoaded;

        public bool IsFullyLoaded => _isFullyLoaded;

        private string _pendingDataDir;
        private string _pendingTextMapEnPath;
        private FileProtectionHelper _pendingProtectionHelper;
        // Weak: a newer pack may replace this one before the graph is read.
        private WeakReference<Dictionary<string, string>> _pendingPack;
        private bool _textsWhole;

        // Only one thread may build the graph. Other callers wait for publication.
        private object _loadSentinel;
        // LazyInitializer needs both fields by reference.
        private bool _loadInitialized;
        private object _loadInitLock = new object();

        private Task _warmUpTask;

        /// <summary>Diagnostic counts can lose concurrent increments.</summary>
        public int HotCacheHits;

        int IGameDialogueContext.HotCacheHits => HotCacheHits;

        public int HotCacheMisses;

        int IGameDialogueContext.HotCacheMisses => HotCacheMisses;

        /// <summary>
        /// Count graph edges because the cache may contain predictions from earlier turns.
        /// </summary>
        public bool HasSingleChainPrediction => _immediateNextIds.Length == 1;

        protected virtual long[] GetNextNodeIds(long nodeId)
            => _nextResolver.Resolve(nodeId, this);

        protected virtual (string title, string type)? ResolveQuestBanner(long questId)
            => _questFmt.Format(questId, this);

        protected virtual string ExtractNpcFirstName(string raw)
            => _nameNorm.ExtractFirstName(raw);

        protected virtual long DisambiguateNode(IReadOnlyList<long> candidates, string npcFilter)
            => _disambig.Disambiguate(candidates, npcFilter, this);

        /// <summary>
        /// Even one successor can falsely match a short typed opening such as “I'm”.
        /// </summary>
        protected virtual int ChainPrefixThresholdSingle => 8;

        /// <summary>Branches often share longer openings, so require a longer prefix.</summary>
        protected virtual int ChainPrefixThresholdMulti => 12;

        /// <summary>A null expected game disables the bundle identity check.</summary>
        protected virtual string ExpectedBundleGame => null;

        protected DialogueContextBase(
            INextNodeResolver nextResolver = null,
            IQuestBannerFormatter questFmt = null,
            INpcNameNormalizer nameNorm = null,
            INpcRoleDisambiguator disambig = null)
        {
            _nextResolver = nextResolver ?? new GraphNextResolver();
            _questFmt = questFmt ?? new DefaultQuestBannerFormatter();
            _nameNorm = nameNorm ?? new TrimNameNormalizer();
            _disambig = disambig ?? new NpcNameDisambiguator();

            _chainCache = new Dictionary<string, HotCacheEntry>(MAX_CHAIN_CACHE, StringComparer.OrdinalIgnoreCase);
            _npcCache = new Dictionary<string, HotCacheEntry>(StringComparer.OrdinalIgnoreCase);
            _contextHistory = new List<string>(MAX_CONTEXT_HISTORY);
            IsLoaded = false;
        }

        private struct HotCacheEntry
        {
            public string Translation;
            public long DialogId;
            public string OriginalEnText;
        }

        private struct QuestInfoEntry
        {
            public ulong TitleHash;
            public string QuestType;
            /// <summary>
            /// Resolve titles once during load. A missing hash leaves the title null.
            /// </summary>
            public string QuestTitle;
        }

        long IDialogueGraphAccessor.ActiveDialogId => _activeDialogId;

        bool IDialogueGraphAccessor.TryGetNode(long id, out DialogNode node)
        {
            if (_dialogGraph != null && _dialogGraph.TryGetValue(id, out node))
                return true;
            node = default;
            return false;
        }

        bool IDialogueGraphAccessor.TryGetTalkNode(long id, out TalkNode node)
        {
            if (_talkIndex != null && _talkIndex.TryGetValue(id, out node))
                return true;
            node = default;
            return false;
        }

        bool IDialogueGraphAccessor.TryGetNpcName(string roleId, out string displayName)
        {
            if (!string.IsNullOrEmpty(roleId) && _npcNames != null && _npcNames.TryGetValue(roleId, out var speaker))
            {
                displayName = speaker.Name;
                return true;
            }
            displayName = null;
            return false;
        }

        bool IDialogueGraphAccessor.TryGetQuestInfo(long questId, out (ulong TitleHash, string QuestType) info)
        {
            if (_questInfo != null && _questInfo.TryGetValue(questId, out var entry))
            {
                info = (entry.TitleHash, entry.QuestType);
                return true;
            }
            info = default;
            return false;
        }

        bool IDialogueGraphAccessor.TryGetTextMapValue(string hashStr, out string text)
        {
            if (!string.IsNullOrEmpty(hashStr) && _textMapEN != null && _textMapEN.TryGetValue(hashStr, out text))
                return true;
            text = null;
            return false;
        }

        /// <summary>
        /// Deferring about 200,000 nodes and a 60 MB English map saves 80–150 MB on a cold boot with 1 GB free.
        /// Warm up off the UI thread when OCR starts. Parsing takes 1–3 seconds on SSD.
        /// </summary>
        public void Load(string dataDir, string textMapEnPath,
            IProgress<(int percent, string message)> progress = null,
            FileProtectionHelper protectionHelper = null,
            Dictionary<string, string> pack = null)
        {
            _lastPrepareFailure = DialoguePrepareFailure.None;
            try
            {
                // Check bundle identity before any deferred load.
                // V1 bundles legitimately lack this sidecar.
                DialoguePrepareFailure metaFailure = ValidateBundleMeta(dataDir, protectionHelper);
                if (metaFailure != DialoguePrepareFailure.None)
                {
                    _lastPrepareFailure = metaFailure;
                    IsLoaded = false;
                    _isFullyLoaded = false;
                    return;
                }

                _pendingDataDir = dataDir;
                _pendingTextMapEnPath = textMapEnPath;
                _pendingProtectionHelper = protectionHelper;
                _pendingPack = pack == null ? null : new(pack);

                // Reset all lazy state together or a game change can reuse the previous graph.
                _loadSentinel = null;
                _loadInitialized = false;
                _isFullyLoaded = false;
                // Reload only outside warm-up. Production creates a new engine for each load.
                _warmUpTask = null;

                IsLoaded = true;

                progress?.Report((100, "Dialogue engine ready (deferred load)"));
                Logger.Log.Info("DialogueContext prepared for lazy load — graph materialises on first hot-path call.");
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Failed to prepare dialogue engine: {ex.Message}");
                _lastPrepareFailure = DialoguePrepareFailure.Other;
                IsLoaded = false;
                _isFullyLoaded = false;
            }
        }

        public void ForceLoadForTests()
        {
            EnsureLoadedCore();
        }

        public Task WarmUpAsync()
        {
            if (_isFullyLoaded || !IsLoaded || _pendingDataDir == null)
                return Task.CompletedTask;
            Task existing = Volatile.Read(ref _warmUpTask);
            if (existing != null)
                return existing;

            var created = new Task(RunWarmUp);
            existing = Interlocked.CompareExchange(ref _warmUpTask, created, null);
            if (existing != null)
                return existing;
            created.Start(TaskScheduler.Default);
            return created;
        }

        private void RunWarmUp()
        {
            try
            {
                Logger.Log.Info("DialogueContext warm-up started on a background thread.");
                EnsureLoadedCore();
                GI_Subtitles.Core.Runtime.RamDiag.SweepAfterLoading();
            }
            catch (Exception ex)
            {
                // The first match can retry loading after a failed warm-up, so warn locally.
                Logger.Log.Warn($"DialogueContext warm-up failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // All matching paths wait for the same initialization.
        // Preparation or parse failure disables prediction.
        private bool EnsureLoadedCore()
        {
            if (_isFullyLoaded)
                return true;
            if (!IsLoaded)
                return false;
            if (_pendingDataDir == null)
                return false;

            LazyInitializer.EnsureInitialized(ref _loadSentinel,
                ref _loadInitialized, ref _loadInitLock,
                () =>
                {
                    LoadCore(_pendingDataDir, _pendingTextMapEnPath, _pendingProtectionHelper,
                        _pendingPack?.TryGetTarget(out var pack) == true ? pack : null);
                    _pendingPack = null;
                    return new object();
                });

            return _isFullyLoaded;
        }

        private void LoadCore(string dataDir, string textMapEnPath, FileProtectionHelper protectionHelper, Dictionary<string, string> pack)
        {
            var sw = Stopwatch.StartNew();
            GI_Subtitles.Core.Runtime.RamDiag.LogCheckpoint("DialogueContext before parse");
            try
            {
                var graphPath = Path.Combine(dataDir, "DialogGraph.json");
                bool graphExists = protectionHelper != null
                    ? DialogGraphDownloader.GraphExists(dataDir, protectionHelper)
                    : File.Exists(graphPath);

                if (!graphExists)
                {
                    // The fallback builds Genshin hashes without a game sidecar. In another game's folder they would pass validation
                    // but resolve nothing and could overwrite ZZZ's English map. Other games require a bundle.
                    bool legacyFallbackApplies =
                        string.IsNullOrEmpty(ExpectedBundleGame) ||
                        string.Equals(ExpectedBundleGame, "genshin", StringComparison.OrdinalIgnoreCase);

                    if (!legacyFallbackApplies)
                    {
                        Logger.Log.Warn(
                            $"DialogGraph missing for \"{ExpectedBundleGame}\" and the legacy " +
                            "GitHub rebuild only knows how to build Genshin — prediction disabled. " +
                            "Expected the gamedata bundle to supply it; check the GamedataSync log lines.");
                        return;
                    }

                    try
                    {
                        DialogGraphDownloader.DownloadAndBuild(dataDir, textMapEnPath,
                            progress: null, protectionHelper);
                    }
                    catch (Exception dlEx)
                    {
                        Logger.Log.Error($"Failed to download dialogue graph: {dlEx.Message}");
                        return;
                    }
                }

                graphExists = protectionHelper != null
                    ? protectionHelper.FileExists(graphPath)
                    : File.Exists(graphPath);
                if (!graphExists)
                {
                    Logger.Log.Warn("DialogGraph.json not found — prediction disabled");
                    return;
                }

                // The source map contains about twice as many lines as the graph needs.
                // Retain only referenced hashes.
                var texts = new Dictionary<ulong, string>();
                LoadDialogGraph(graphPath, texts, protectionHelper);
                var speakers = new List<(string Id, ulong Name)>();
                bool Has(string file, out string path)
                {
                    path = Path.Combine(dataDir, file);
                    return protectionHelper?.FileExists(path) ?? File.Exists(path);
                }
                if (Has("NpcNames.json", out string npcPath)) LoadNpcNames(npcPath, speakers, texts, protectionHelper);
                if (Has("TalkIndex.json", out string talkPath)) LoadTalkIndex(talkPath, protectionHelper);
                if (Has("QuestInfo.json", out string questPath)) LoadQuestInfo(questPath, texts, protectionHelper);

                _textsWhole = ReadTexts(textMapEnPath, texts, pack);
                PlaceTexts(texts, speakers);
                MarkTalks();
                BuildTextToDialogIndex();
                BuildNpcNameReverseIndex();
                _dialogGraph.TrimExcess();

                _isFullyLoaded = true;
                sw.Stop();
                Logger.Log.Info($"DialogueContext lazy-init: loaded {_dialogGraph?.Count ?? 0} nodes, " +
                               $"{_textToDialogIds?.Count ?? 0} text entries in {sw.ElapsedMilliseconds} ms " +
                               $"(residual textmap: {_textMapEN?.Count ?? 0} entries)");
                GI_Subtitles.Core.Runtime.RamDiag.LogCheckpoint("DialogueContext after parse");
            }
            catch (Exception ex)
            {
                sw.Stop();
                Logger.Log.Error($"Failed to load dialogue graph on-demand after {sw.ElapsedMilliseconds} ms: {ex.Message}");
                _isFullyLoaded = false;
            }
        }

        /// <summary>False when the file ends in damage: the lines before that are used.</summary>
        private static bool ReadTexts(string path, Dictionary<ulong, string> texts, Dictionary<string, string> pack)
        {
            if (!File.Exists(path)) return false;
            Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> packLines = default;
            bool shared = pack?.TryGetAlternateLookup(out packLines) == true;
            try
            {
                using var reader = new Utf8StreamJsonReader(File.OpenRead(path));
                reader.Read();
                while (reader.Read())
                {
                    if (reader.TokenType != JsonTokenType.PropertyName) continue;
                    bool wanted = reader.TryGetUInt64Text(out ulong hash) && texts.ContainsKey(hash);
                    reader.Read();
                    if (!wanted)
                    {
                        if (reader.TokenType != JsonTokenType.String) reader.Skip();
                    }
                    else if (ReadText(reader) is { } text)
                    {
                        // Share a string when the raw line already equals its pack key.
                        texts[hash] = shared && packLines.TryGetValue(text, out string key, out _) ? key : text;
                    }
                }
                return true;
            }
            catch (JsonException ex)
            {
                Logger.Log.Warn($"The English text file is damaged after {ex.BytePositionInLine:N0} bytes; the lines before that are used.");
                return false;
            }
        }

        // The public maps hold a line as a plain string or wrapped: {"value":"Follow me"}.
        private static string ReadText(Utf8StreamJsonReader reader)
        {
            if (reader.TokenType == JsonTokenType.String) return reader.GetString();
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                return null;
            }
            string text = null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                bool isText = reader.GetString() is "value" or "text" or "str";
                reader.Read();
                if (reader.TokenType != JsonTokenType.String) reader.Skip();
                else if (isText) text ??= reader.GetString();
            }
            return text;
        }

        private void PlaceTexts(Dictionary<ulong, string> texts, List<(string Id, ulong Name)> speakers)
        {
            foreach (long id in _dialogGraph.Keys)
            {
                ref var node = ref CollectionsMarshal.GetValueRefOrNullRef(_dialogGraph, id);
                if (node.ContentHash != 0) node.EnText = texts[node.ContentHash];
            }

            _npcNames = new();
            foreach (var (id, hash) in speakers)
                if (texts[hash] is { Length: > 0 } name) _npcNames[id] = (hash, name);

            _textMapEN = new Dictionary<string, string>(StringComparer.Ordinal);
            if (_questInfo == null) return;
            foreach (long id in _questInfo.Keys)
            {
                ref var quest = ref CollectionsMarshal.GetValueRefOrNullRef(_questInfo, id);
                quest.QuestTitle = texts[quest.TitleHash];
                if (!string.IsNullOrEmpty(quest.QuestTitle)) _textMapEN[quest.TitleHash.ToString()] = quest.QuestTitle;
            }
        }

        // Reject unreadable or mismatched metadata when a game is expected.
        private DialoguePrepareFailure ValidateBundleMeta(string dataDir, FileProtectionHelper protectionHelper)
        {
            if (string.IsNullOrEmpty(ExpectedBundleGame))
                return DialoguePrepareFailure.None;

            string metaPath = Path.Combine(dataDir, "BundleMeta.json");
            bool metaExists = protectionHelper != null
                ? protectionHelper.FileExists(metaPath)
                : File.Exists(metaPath);
            if (!metaExists)
                return DialoguePrepareFailure.None;

            SafeFile.WaitUntilReadable(Path.ChangeExtension(metaPath, ".gisub"));
            try
            {
                string bundleGame = ReadBundleMetaGame(metaPath, protectionHelper);
                if (string.IsNullOrEmpty(bundleGame))
                    return DialoguePrepareFailure.None; // v1 can omit extension

                if (!string.Equals(bundleGame, ExpectedBundleGame, StringComparison.OrdinalIgnoreCase))
                {
                    Logger.Log.Error(
                        $"BundleMeta game mismatch: expected \"{ExpectedBundleGame}\" " +
                        $"but bundle declares \"{bundleGame}\". Refusing to load.");
                    return DialoguePrepareFailure.Other;
                }
                return DialoguePrepareFailure.None;
            }
            catch (Exception ex) when (CryptoFailure.IsCryptographic(ex))
            {
                // Fingerprint changes, copied profiles and rotated
                // keys can all require a fresh download.
                Logger.Log.Warn(
                    $"BundleMeta for \"{ExpectedBundleGame}\" was encrypted on another device ({ex.Message}); " +
                    "refusing to load until the gamedata bundle is re-downloaded.");
                return DialoguePrepareFailure.StaleMachineBoundFile;
            }
            catch (Exception ex) when (CryptoFailure.IsDamaged(ex))
            {
                Logger.Log.Warn($"BundleMeta for \"{ExpectedBundleGame}\" is damaged ({ex.Message}); refusing to load until the gamedata bundle is re-downloaded.");
                return DialoguePrepareFailure.DamagedFile;
            }
            catch (Exception ex) when (SafeFile.IsHeld(ex))
            {
                Logger.Log.Warn($"BundleMeta for \"{ExpectedBundleGame}\" is held by another program ({ex.Message}); no prediction until the next load.");
                return DialoguePrepareFailure.Other;
            }
            catch (Exception ex)
            {
                // A corrupt sidecar can indicate an interrupted split. Existence checks alone cannot detect partial data,
                // and loading it would silently degrade matching.
                Logger.Log.Error($"BundleMeta parse failed ({ex.Message}); refusing to load because ExpectedBundleGame is set.");
                return DialoguePrepareFailure.Other;
            }
        }

        private static string ReadBundleMetaGame(string metaPath, FileProtectionHelper protectionHelper)
        {
            // Accept protected sidecars as well as plain JSON.
            using (var stream = protectionHelper != null
                ? protectionHelper.OpenForReading(metaPath)
                : (Stream)File.OpenRead(metaPath))
            {
                // Sidecars normally fit in a single buffer under 1 KB.
                byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(4096);
                try
                {
                    int total = 0;
                    int read;
                    while ((read = stream.Read(rented, total, rented.Length - total)) > 0)
                    {
                        total += read;
                        if (total == rented.Length)
                        {
                            byte[] bigger = System.Buffers.ArrayPool<byte>.Shared.Rent(rented.Length * 2);
                            Buffer.BlockCopy(rented, 0, bigger, 0, total);
                            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
                            rented = bigger;
                        }
                    }

                    var reader = new System.Text.Json.Utf8JsonReader(
                        new ReadOnlySpan<byte>(rented, 0, total),
                        isFinalBlock: true,
                        state: default);
                    return ExtractExtensionGame(ref reader);
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        private static string ExtractExtensionGame(ref System.Text.Json.Utf8JsonReader reader)
        {
            if (!reader.Read() || reader.TokenType != System.Text.Json.JsonTokenType.StartObject)
                return null;

            int depth = 1;
            while (reader.Read())
            {
                if (reader.TokenType == System.Text.Json.JsonTokenType.EndObject)
                {
                    depth--;
                    if (depth == 0) return null;
                    continue;
                }

                if (reader.TokenType == System.Text.Json.JsonTokenType.PropertyName && depth == 1)
                {
                    bool isExtension = reader.ValueTextEquals("extension");
                    if (!reader.Read()) return null;

                    if (isExtension && reader.TokenType == System.Text.Json.JsonTokenType.StartObject)
                    {
                        int extDepth = 1;
                        while (reader.Read())
                        {
                            if (reader.TokenType == System.Text.Json.JsonTokenType.EndObject)
                            {
                                extDepth--;
                                if (extDepth == 0) return null;
                                continue;
                            }
                            if (reader.TokenType == System.Text.Json.JsonTokenType.StartObject ||
                                reader.TokenType == System.Text.Json.JsonTokenType.StartArray)
                            {
                                reader.TrySkip();
                                continue;
                            }
                            if (reader.TokenType == System.Text.Json.JsonTokenType.PropertyName && extDepth == 1)
                            {
                                bool isGame = reader.ValueTextEquals("game");
                                if (!reader.Read()) return null;
                                if (isGame && reader.TokenType == System.Text.Json.JsonTokenType.String)
                                    return reader.GetString();
                                if (reader.TokenType == System.Text.Json.JsonTokenType.StartObject ||
                                    reader.TokenType == System.Text.Json.JsonTokenType.StartArray)
                                    reader.TrySkip();
                            }
                        }
                        return null;
                    }
                    else if (reader.TokenType == System.Text.Json.JsonTokenType.StartObject ||
                             reader.TokenType == System.Text.Json.JsonTokenType.StartArray)
                    {
                        reader.TrySkip();
                    }
                    // Read already consumed scalar values.
                }
            }
            return null;
        }

        /// <summary>
        /// Do not call OnTextMatched for a typed prefix.
        /// Advancing early can skip the actual dialogue node.
        /// </summary>
        public string TryHotCacheMatch(string normalizedInput, out string matchedKey, out bool isPartialMatch)
        {
            matchedKey = "";
            isPartialMatch = false;
            if (!EnsureLoadedCore())
                return null;
            if (_chainCache.Count == 0 && _npcCache.Count == 0)
                return null;

            lock (_lock)
            {
                if (_chainCache.TryGetValue(normalizedInput, out var chainEntry))
                {
                    matchedKey = chainEntry.OriginalEnText;
                    HotCacheHits++;
                    return chainEntry.Translation;
                }

                // Allow common OCR substitutions such as l/1 and O/0.
                int fuzzyThreshold = normalizedInput.Length >= 20 ? 3 : 2;
                var chainNearest = new NearestLine();

                foreach (var kvp in _chainCache)
                {
                    int shorter = Math.Min(normalizedInput.Length, kvp.Key.Length);
                    int longer = Math.Max(normalizedInput.Length, kvp.Key.Length);
                    // One letter off a two-letter reply is another word: "No." is not "So?".
                    if (normalizedInput.Length < 3 || longer - shorter > shorter / 5 + 1)
                        continue;

                    chainNearest.Offer(QuickEditDistance(normalizedInput, kvp.Key, chainNearest.Bound(fuzzyThreshold - 1)), fuzzyThreshold - 1, kvp.Value, false);
                }

                if (chainNearest.IsClear)
                {
                    matchedKey = chainNearest.Entry.OriginalEnText;
                    HotCacheHits++;
                    return chainNearest.Entry.Translation;
                }

                int chainMinPrefix = _immediateNextIds.Length == 1
                    ? ChainPrefixThresholdSingle
                    : ChainPrefixThresholdMulti;
                // Several successors can share even a long prefix.
                // Wait for a unique match so graph insertion order cannot decide.
                if (normalizedInput.Length >= chainMinPrefix)
                {
                    HotCacheEntry? chainPrefixMatch = null;
                    int chainMatchCount = 0;

                    foreach (var kvp in _chainCache)
                    {
                        if (kvp.Key.Length > normalizedInput.Length &&
                            kvp.Key.StartsWith(normalizedInput, StringComparison.Ordinal))
                        {
                            chainMatchCount++;
                            if (chainMatchCount == 1) chainPrefixMatch = kvp.Value;
                            else break;
                        }
                    }

                    if (chainMatchCount == 1 && chainPrefixMatch.HasValue)
                    {
                        matchedKey = chainPrefixMatch.Value.OriginalEnText;
                        isPartialMatch = true;
                        HotCacheHits++;
                        return chainPrefixMatch.Value.Translation;
                    }
                }

                if (_npcCache.TryGetValue(normalizedInput, out var npcEntry))
                {
                    matchedKey = npcEntry.OriginalEnText;
                    HotCacheHits++;
                    return npcEntry.Translation;
                }

                // Ambiguous speaker prefixes must wait for more text.
                if (normalizedInput.Length >= 10)
                {
                    HotCacheEntry? singleMatch = null;
                    string singleMatchKey = null;
                    int matchCount = 0;

                    foreach (var kvp in _npcCache)
                    {
                        if (kvp.Key.Length > normalizedInput.Length &&
                            kvp.Key.StartsWith(normalizedInput, StringComparison.Ordinal))
                        {
                            matchCount++;
                            if (matchCount == 1)
                            {
                                singleMatch = kvp.Value;
                                singleMatchKey = kvp.Value.OriginalEnText;
                            }
                            else
                            {
                                break;
                            }
                        }
                    }

                    if (matchCount == 1 && singleMatch.HasValue)
                    {
                        matchedKey = singleMatchKey;
                        isPartialMatch = true;
                        HotCacheHits++;
                        return singleMatch.Value.Translation;
                    }
                }

                // Compare complete lines within ten characters of each other. For shorter typed fragments, compare only
                // the equal-length prefix with a stricter error limit, or the missing suffix alone would reject the line.
                if (normalizedInput.Length >= 8 && _npcCache.Count > 0)
                {
                    var nearest = new NearestLine();
                    int fullThreshold   = Math.Max(3, normalizedInput.Length / 5);
                    int prefixThreshold = Math.Max(2, normalizedInput.Length / 8);

                    foreach (var kvp in _npcCache)
                    {
                        int dist;
                        bool isPrefixMode;
                        if (kvp.Key.Length > normalizedInput.Length + 10)
                        {
                            string cachedPrefix = kvp.Key.Substring(0, normalizedInput.Length);
                            dist = QuickEditDistance(normalizedInput, cachedPrefix, nearest.Bound(prefixThreshold));
                            isPrefixMode = true;
                        }
                        else
                        {
                            dist = QuickEditDistance(normalizedInput, kvp.Key, nearest.Bound(fullThreshold));
                            isPrefixMode = false;
                        }
                        nearest.Offer(dist, isPrefixMode ? prefixThreshold : fullThreshold, kvp.Value, isPrefixMode);
                    }

                    if (nearest.IsClear)
                    {
                        matchedKey = nearest.Entry.OriginalEnText;
                        // A prefix hit must leave the chain in place
                        // until the full line confirms it.
                        isPartialMatch = nearest.IsStart;
                        HotCacheHits++;
                        return nearest.Entry.Translation;
                    }
                }
            }

            HotCacheMisses++;
            return null;
        }

        // On 2,814 partial Genshin reads, margins 0, 1, 2 and 3 gave 182/137, 140/184, 109/216 and 92/236
        // wrong/unanswered reads respectively. Compare against candidates with a different translation.
        private const int NearestLineMargin = 2;

        // Near ties such as “Bye, Thoma!” and “Bye, Arama!”
        // cannot identify either line reliably.
        private struct NearestLine
        {
            private int _best, _second;
            public HotCacheEntry Entry;
            public bool IsStart;

            public NearestLine() => _best = _second = int.MaxValue;

            public readonly int Bound(int reach) => Math.Min(reach + 1, _best) + NearestLineMargin;

            public void Offer(int distance, int reach, in HotCacheEntry entry, bool isStart)
            {
                if (distance >= Bound(reach)) return;
                if (distance <= reach && distance < _best)
                {
                    if (Entry.Translation != entry.Translation) _second = Math.Min(_second, _best);
                    _best = distance;
                    Entry = entry;
                    IsStart = isStart;
                }
                else if (distance < _second && Entry.Translation != entry.Translation) _second = distance;
            }

            public readonly bool IsClear => _best != int.MaxValue && _second - _best >= NearestLineMargin;
        }

        /// <summary>
        /// Shared content hashes need the same speaker
        /// disambiguation used when advancing the graph.
        /// </summary>
        public long FindNodeByText(string enText, string npcFilter = null)
        {
            if (string.IsNullOrEmpty(enText) || !EnsureLoadedCore() || _textToDialogIds == null)
                return 0;

            string normalized = OptimizedMatcher.NormalizeInput(enText, true);
            if (string.IsNullOrEmpty(normalized))
                return 0;

            lock (_lock)
            {
                if (!_textToDialogIds.TryGetValue(normalized, out var ids))
                    return 0;

                return DisambiguateNode(ids, npcFilter);
            }
        }

        /// <inheritdoc/>
        public bool CanVouchForLines => EnsureLoadedCore() && _textsWhole && _textToDialogIds != null && _textToDialogIds.Count > 0;

        public bool IsDialogueLine(string enText)
        {
            if (string.IsNullOrEmpty(enText) || !EnsureLoadedCore() || _textToDialogIds == null)
                return false;
            string normalized = OptimizedMatcher.NormalizeInput(enText, true);
            if (normalized.Length == 0) return false;
            lock (_lock)
                return _textToDialogIds.TryGetValue(normalized, out _);
        }

        public bool IsPredictedLine(string packKey)
        {
            if (string.IsNullOrEmpty(packKey) || !EnsureLoadedCore()) return false;
            lock (_lock) return _chainCache.ContainsKey(OptimizedMatcher.NormalizeInput(packKey, true));
        }

        public bool SaysLine(string detectedNpcName, string enText)
        {
            if (string.IsNullOrEmpty(detectedNpcName) || string.IsNullOrEmpty(enText) || !EnsureLoadedCore() ||
                _textToDialogIds == null || _npcNameToRoleIds == null) return false;
            string name = ExtractNpcFirstName(detectedNpcName);
            if (string.IsNullOrEmpty(name)) return false;
            lock (_lock)
            {
                if (!_npcNameToRoleIds.TryGetValue(name, out var roles) ||
                    !_textToDialogIds.TryGetValue(OptimizedMatcher.NormalizeInput(enText, true), out var ids)) return false;
                foreach (long id in ids)
                    if (_dialogGraph.TryGetValue(id, out var node) && roles.Contains(node.RoleId)) return true;
                return false;
            }
        }

        // Lesson lookups use immutable tables only after loading,
        // so they neither lock nor trigger a load.

        internal long ActiveNode => _activeDialogId;

        // Only a unique named character can identify the speaker for a lesson.
        internal (bool IsDialogue, string Speaker) StudyDialogue(string key)
        {
            if (!_isFullyLoaded || _textToDialogIds == null || string.IsNullOrEmpty(key)) return default;
            string normalized = OptimizedMatcher.NormalizeInput(key, true);
            if (normalized.Length == 0) return default;
            if (!_textToDialogIds.TryGetValue(normalized, out var ids)) return default;
            if (ids.Count == 1 && _dialogGraph.TryGetValue(ids[0], out var node) && node.EnText == key &&
                !string.IsNullOrEmpty(node.RoleId) && _npcNames != null &&
                _npcNames.TryGetValue(node.RoleId, out var speaker) && IsStudySpeaker(node, speaker.Hash) &&
                IsPlainName(speaker.Name)) return (true, speaker.Name.Trim());
            return (true, null);
        }

        internal IReadOnlyList<AnswerCandidate> StudyReplies(string key, long nodeId, string playerRole,
            Dictionary<string, string> translationDict)
        {
            // An unknown line leaves the graph on an earlier node.
            // Its answers do not belong to this line.
            if (playerRole == null || !_isFullyLoaded || _textToDialogIds == null ||
                !_textToDialogIds.TryGetValue(OptimizedMatcher.NormalizeInput(key, true), out var ids) || !ids.Contains(nodeId))
                return Array.Empty<AnswerCandidate>();
            string[] role = { playerRole };
            var replies = new List<AnswerCandidate>();
            foreach (long next in GetNextNodeIds(nodeId) ?? Array.Empty<long>())
                if (_dialogGraph.TryGetValue(next, out var node) && HasRole(node, role))
                    replies.Add(ToCandidate(next, node, translationDict));
            return replies;
        }

        // The page refuses markup, and a stand-in for the player is nobody's name.
        private static bool IsPlainName(string raw)
        {
            string name = raw.Trim();
            return name.Length <= 80 && name.Any(char.IsLetter) && !name.AsSpan().ContainsAny("{}<>[]?#") &&
                name is not ("NPC" or "Player" or "Player Name" or "You" or "Rover" or "Endministrator" or "Trailblazer") &&
                !name.Any(c => char.IsControl(c) || char.IsSurrogate(c) || char.GetUnicodeCategory(c) is
                    System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.PrivateUse or
                    System.Globalization.UnicodeCategory.OtherNotAssigned);
        }

        private static bool IsStudySpeaker(in DialogNode node, ulong actorNameHash)
        {
            // Genshin marks characters by role.
            // Other builders require agreement between actor and displayed name hash.
            if (node.RoleType is "NPC" or "TALK_ROLE_NPC") return true;
            if (node.NameHash == 0 || node.NameHash != actorNameHash) return false;
            string role = node.RoleType ?? "";
            int perform = role.IndexOf("_P", StringComparison.Ordinal);
            return role.Length == 0 && node.RoleId == actorNameHash.ToString(System.Globalization.CultureInfo.InvariantCulture)
                || (perform < 0 || int.TryParse(role.AsSpan(perform + 2), out _)) &&
                    role.AsSpan(0, perform < 0 ? role.Length : perform) is "ZZZ_CHAT" or "ZZZ_GALGAME" or "ZZZ_BUBBLE" or "ZZZ_CUTSCENE";
        }

        public bool IsKnownSpeaker(string detectedNpcName)
        {
            if (string.IsNullOrWhiteSpace(detectedNpcName) || !EnsureLoadedCore() || _npcNameToRoleIds == null)
                return false;
            string normName = ExtractNpcFirstName(detectedNpcName);
            if (string.IsNullOrEmpty(normName)) return false;
            lock (_lock)
                return _npcNameToRoleIds.ContainsKey(normName);
        }

        public bool IsSpeakerName(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || !EnsureLoadedCore() || _speakerNames == null)
                return false;
            string normalized = OptimizedMatcher.NormalizeInput(text, true);
            if (normalized.Length == 0) return false;
            lock (_lock)
                return _speakerNames.Contains(normalized);
        }

        public void SetCurrentDialog(long dialogId, Dictionary<string, string> translationDict)
        {
            if (dialogId == 0 || !EnsureLoadedCore() || _dialogGraph == null)
                return;

            lock (_lock)
            {
                if (!_dialogGraph.TryGetValue(dialogId, out var node))
                    return;

                _activeDialogId = dialogId;
                // Use the same edge resolver as OnTextMatched so voice links
                // and external references remain consistent.
                _immediateNextIds = GetNextNodeIds(dialogId) ?? Array.Empty<long>();

                PopulateHotCache(dialogId, translationDict, depth: 5);
            }
        }

        /// <summary>
        /// Preload on name detection so the cache is ready before the first body match.
        /// </summary>
        public void PreloadForNpc(string detectedNpcName, Dictionary<string, string> translationDict)
        {
            if (string.IsNullOrEmpty(detectedNpcName) || !EnsureLoadedCore() ||
                _npcNameToRoleIds == null || _npcToDialogIds == null)
                return;

            string normName = ExtractNpcFirstName(detectedNpcName);
            if (string.IsNullOrEmpty(normName))
                return;

            lock (_lock)
            {
                if (_loadedNpcs.Contains(normName))
                    return;

                _loadedNpcs.Add(normName);

                // Preserve chain predictions during an active conversation.
                if (_chainCache.Count == 0)
                {
                    _activeDialogId = 0;
                    _immediateNextIds = Array.Empty<long>();
                }

                if (!_npcNameToRoleIds.TryGetValue(normName, out var roleIds))
                    return;

                int loaded = 0;
                long started = Stopwatch.GetTimestamp();
                foreach (string roleId in roleIds)
                {
                    if (!_npcToDialogIds.TryGetValue(roleId, out var dialogIds))
                        continue;
                    foreach (long dialogId in dialogIds)
                    {
                        if (_npcCache.Count >= MAX_NPC_CACHE) break;
                        if (!_dialogGraph.TryGetValue(dialogId, out var node)) continue;
                        loaded += TryAddToCache(_npcCache, dialogId, node, translationDict);
                    }
                }

                if (loaded > 0 && Logger.IsDebugEnabled)
                {
                    Logger.Log.Debug(Logger.Dialogue($"Pre-loaded {loaded} first-lines for NPC \"{normName}\" in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms"));
                }
            }
        }

        // Callers hold _lock. Cache a confirmed translation under its
        // OCR form even when no graph node matches.
        private void LearnOrphanBodyMatch(string normalized, string enText,
            Dictionary<string, string> translationDict)
        {
            if (string.IsNullOrEmpty(normalized) || string.IsNullOrEmpty(enText))
                return;
            if (translationDict == null || _npcCache.ContainsKey(normalized))
                return;
            if (!translationDict.TryGetValue(enText, out var pl) || string.IsNullOrEmpty(pl))
                return;

            if (_npcCache.Count >= MAX_NPC_CACHE + MAX_LEARNED_LINES)
            {
                try { Common.Logger.Log.Info($"[HotCache] _npcCache reached {_npcCache.Count} entries — flushing to prevent unbounded growth."); }
                catch { }
                _npcCache.Clear();
                _loadedNpcs.Clear(); // or the speaker's own lines would stay away until the conversation ends
            }

            _npcCache[normalized] = new HotCacheEntry
            {
                Translation = pl,
                DialogId = 0, // no graph node backs this entry
                OriginalEnText = enText,
            };
        }

        private int TryAddToCache(Dictionary<string, HotCacheEntry> cache, long dialogId,
            DialogNode node, Dictionary<string, string> translationDict)
        {
            // Using the resolved node text avoids about 200,000 hash lookups.
            if (string.IsNullOrEmpty(node.EnText)) return 0;

            string enText = PackLine(node.EnText, translationDict, out string translation);
            string normalized = OptimizedMatcher.NormalizeInput(enText, true);
            if (string.IsNullOrEmpty(normalized) || cache.ContainsKey(normalized)) return 0;

            if (string.IsNullOrEmpty(translation)) return 0;

            // Partial speaker coverage is acceptable at the cap because
            // immediate predictions remain separate.
            if (ReferenceEquals(cache, _npcCache) && cache.Count >= MAX_NPC_CACHE)
            {
                return 0;
            }

            cache[normalized] = new HotCacheEntry
            {
                Translation = translation,
                DialogId = dialogId,
                OriginalEnText = enText,
            };
            return 1;
        }

        public void OnTextMatched(string matchedEnText, string detectedNpcName,
            Dictionary<string, string> translationDict)
        {
            if (!EnsureLoadedCore() || _textToDialogIds == null)
                return;

            lock (_lock)
            {
                _contextHistory.Add(matchedEnText);
                if (_contextHistory.Count > MAX_CONTEXT_HISTORY)
                    _contextHistory.RemoveAt(0);

                string normalized = OptimizedMatcher.NormalizeInput(matchedEnText, true);

                _chainCache.Remove(normalized);

                if (!_textToDialogIds.TryGetValue(normalized, out var candidateIds))
                {
                    // OCR errors and version drift can leave a valid translation without a graph node. Keep the chain for resync
                    // and cache the text with ID zero so it cannot anchor predictions.
                    LearnOrphanBodyMatch(normalized, matchedEnText, translationDict);
                    return;
                }

                _trail[_trailNext++ % _trail.Length] = (candidateIds, DateTime.UtcNow);

                long bestDialogId = DisambiguateNode(candidateIds, detectedNpcName);
                if (bestDialogId == 0)
                    return;

                _activeDialogId = bestDialogId;

                _immediateNextIds = GetNextNodeIds(bestDialogId) ?? Array.Empty<long>();

                // Accumulate predictions across all branches so
                // player choices remain available.
                PopulateHotCache(bestDialogId, translationDict, depth: 5);
            }
        }

        public void Reset()
        {
            // Reset must work before first use without loading the graph.
            lock (_lock)
            {
                _activeDialogId = 0;
                _immediateNextIds = Array.Empty<long>();
                _chainCache.Clear();
                _npcCache.Clear();
                _loadedNpcs.Clear();
                _contextHistory.Clear();
            }
        }

        public PredictionResult? GetSingleChainPrediction()
        {
            // Immediate predictions exist only after matching has loaded the graph.
            // Avoid initialization while idle.
            if (_immediateNextIds.Length != 1) return null;
            if (!_isFullyLoaded) return null;

            lock (_lock)
            {
                if (_immediateNextIds.Length != 1) return null;
                long nextId = _immediateNextIds[0];

                if (_dialogGraph == null || !_dialogGraph.TryGetValue(nextId, out var nextNode)) return null;

                string enText = nextNode.EnText;
                if (string.IsNullOrEmpty(enText)) return null;
                enText = PackLine(enText, null, out _);

                string normalized = OptimizedMatcher.NormalizeInput(enText, true);
                if (!string.IsNullOrEmpty(normalized) && _chainCache.TryGetValue(normalized, out var entry))
                {
                    return new PredictionResult
                    {
                        Translation = entry.Translation,
                        EnText = entry.OriginalEnText,
                    };
                }

                return null;
            }
        }

        public IReadOnlyList<AnswerCandidate> GetAnswerCandidates(IReadOnlyList<string> optionRoles,
            Dictionary<string, string> translationDict)
        {
            // Never loads the graph: an answers read must not pay for it. OnTextMatched already has.
            if (!_isFullyLoaded || _dialogGraph == null || optionRoles == null || optionRoles.Count == 0)
                return Array.Empty<AnswerCandidate>();

            List<AnswerCandidate> results = null;
            lock (_lock)
            {
                foreach (long nextId in _immediateNextIds)
                {
                    if (_dialogGraph.TryGetValue(nextId, out var node) && HasRole(node, optionRoles))
                        (results ??= new List<AnswerCandidate>(_immediateNextIds.Length)).Add(ToCandidate(nextId, node, translationDict));
                }
            }
            return results ?? (IReadOnlyList<AnswerCandidate>)Array.Empty<AnswerCandidate>();
        }

        public IReadOnlyList<AnswerCandidate> GetOptionLinesByText(string rowText, IReadOnlyList<string> optionRoles,
            Dictionary<string, string> translationDict)
        {
            if (!_isFullyLoaded || _dialogGraph == null || _textToDialogIds == null || optionRoles == null || optionRoles.Count == 0)
                return Array.Empty<AnswerCandidate>();
            string normalized = OptimizedMatcher.NormalizeInput(rowText, true);
            if (normalized.Length == 0) return Array.Empty<AnswerCandidate>();

            List<AnswerCandidate> results = null;
            lock (_lock)
            {
                if (!_textToDialogIds.TryGetValue(normalized, out var ids)) return Array.Empty<AnswerCandidate>();
                foreach (long id in ids)
                {
                    if (_dialogGraph.TryGetValue(id, out var node) && HasRole(node, optionRoles))
                        (results ??= new List<AnswerCandidate>(ids.Count)).Add(ToCandidate(id, node, translationDict));
                }
            }
            return results ?? (IReadOnlyList<AnswerCandidate>)Array.Empty<AnswerCandidate>();
        }

        // Exact equality: WuWa's WUWA_OPTION_MENU and SYSTEM_OPTION items share the prefix and are not choices.
        private static bool HasRole(in DialogNode node, IReadOnlyList<string> roles)
        {
            if (string.IsNullOrEmpty(node.EnText) || node.RoleType == null) return false;
            for (int i = 0; i < roles.Count; i++)
                if (string.Equals(node.RoleType, roles[i], StringComparison.Ordinal)) return true;
            return false;
        }

        // The pack keys lines by their cleaned text (male branch, no markup); the screen shows that text too.
        private static string PackLine(string raw, Dictionary<string, string> translationDict, out string translation)
        {
            string text = PackKeyText.MayDiffer(raw) ? PackKeyText.Clean(raw) : raw.Trim();
            translation = null;
            if (translationDict != null && !translationDict.TryGetValue(text, out translation))
                translationDict.TryGetValue(raw, out translation);
            return text;
        }

        private static AnswerCandidate ToCandidate(long id, in DialogNode node, Dictionary<string, string> translationDict)
        {
            string text = PackLine(node.EnText, translationDict, out string translation);
            return new AnswerCandidate(id, text, OptimizedMatcher.NormalizeInput(text, true),
                string.IsNullOrEmpty(translation) ? null : translation);
        }

        public (string title, string type)? GetCurrentQuestInfo()
        {
            // A nonzero active ID already implies a loaded graph.
            if (_activeDialogId == 0 || !_isFullyLoaded || _talkIndex == null)
                return null;

            lock (_lock)
            {
                if (!TryGetTalkOf(_activeDialogId, out var talk) || talk.QuestId == 0)
                    return null;

                return ResolveQuestBanner(talk.QuestId);
            }
        }

        public string GetPlayedQuestTitle(DateTime nowUtc)
        {
            if (!_isFullyLoaded || _questInfo == null || _talkIndex == null) return null;
            lock (_lock)
            {
                long quest = 0;
                ArraySegment<long> newest = default;
                for (int back = 1; back <= Math.Min(_trailNext, _trail.Length); back++)
                {
                    var (nodes, at) = _trail[(_trailNext - back) % _trail.Length];
                    if ((nowUtc - at).Duration() > QuestPlayedFor) return null;
                    long said = OnlyQuestOf(nodes);
                    if (said == 0) continue;
                    if (quest == 0) (quest, newest) = (said, nodes);
                    else if (said != quest) return null;
                    // One line can sit under two keys, in two lists: only other nodes are a second proof.
                    else if (!nodes.Any(newest.Contains)) return UniqueTitleOf(quest);
                }
                return null;
            }
        }

        // Return zero unless every node with this text belongs to the same quest.
        private long OnlyQuestOf(ArraySegment<long> nodes)
        {
            long quest = 0;
            foreach (long id in nodes)
            {
                if (_nodesOfManyQuests.Contains(id) || !TryGetTalkOf(id, out var talk) || talk.QuestId == 0 ||
                    (quest != 0 && talk.QuestId != quest)) return 0;
                quest = talk.QuestId;
            }
            return quest;
        }

        private string UniqueTitleOf(long questId)
        {
            if (!_questInfo.TryGetValue(questId, out var quest) || string.IsNullOrWhiteSpace(quest.QuestTitle)) return null;
            foreach (var other in _questInfo)
                if (other.Key != questId && other.Value.QuestTitle == quest.QuestTitle) return null;
            return quest.QuestTitle;
        }

        public string GetTranslatedQuestTitle(Dictionary<string, string> translationDict)
        {
            var questInfo = GetCurrentQuestInfo();
            if (questInfo == null || translationDict == null) return null;

            string enTitle = questInfo.Value.title;
            if (translationDict.TryGetValue(enTitle, out var translated))
                return translated;

            return enTitle;
        }

        private void LoadDialogGraph(string path,
            Dictionary<ulong, string> texts,
            FileProtectionHelper protectionHelper = null)
        {
            _dialogGraph = new Dictionary<long, DialogNode>();
            // Share repeated role and speaker strings across nodes.
            var roleTypeIntern = new Dictionary<string, string>(StringComparer.Ordinal);
            var roleIdIntern = new Dictionary<string, string>(StringComparer.Ordinal);

            using (var stream = protectionHelper != null
                ? protectionHelper.OpenForReading(path)
                : (Stream)File.OpenRead(path))
            using (var jsonReader = new Utf8StreamJsonReader(stream, leaveOpen: true))
            {
                jsonReader.Read();
                while (jsonReader.Read())
                {
                    if (jsonReader.TokenType == JsonTokenType.PropertyName)
                    {
                        string idStr = jsonReader.GetString();
                        if (!long.TryParse(idStr, out long dialogId))
                        {
                            jsonReader.Skip();
                            continue;
                        }

                        jsonReader.Read();
                        var node = new DialogNode();
                        var nextList = new List<long>();

                        while (jsonReader.Read() && jsonReader.TokenType != JsonTokenType.EndObject)
                        {
                            if (jsonReader.TokenType != JsonTokenType.PropertyName) continue;
                            string prop = jsonReader.GetString();
                            jsonReader.Read();

                            switch (prop)
                            {
                                case "h":
                                    node.ContentHash = jsonReader.GetUInt64();
                                    break;
                                case "nh":
                                    node.NameHash = jsonReader.GetUInt64();
                                    break;
                                case "n":
                                    if (jsonReader.TokenType == JsonTokenType.StartArray)
                                    {
                                        while (jsonReader.Read() && jsonReader.TokenType != JsonTokenType.EndArray)
                                        {
                                            if (jsonReader.HasValue)
                                                nextList.Add(jsonReader.GetInt64());
                                        }
                                    }
                                    break;
                                case "rt":
                                    {
                                        string rt = jsonReader.GetString();
                                        if (rt != null)
                                        {
                                            if (!roleTypeIntern.TryGetValue(rt, out var canonical))
                                            {
                                                canonical = rt;
                                                roleTypeIntern[rt] = canonical;
                                            }
                                            node.RoleType = canonical;
                                        }
                                    }
                                    break;
                                case "ri":
                                    {
                                        string ri = jsonReader.GetString();
                                        if (ri != null)
                                        {
                                            if (!roleIdIntern.TryGetValue(ri, out var canonical))
                                            {
                                                canonical = ri;
                                                roleIdIntern[ri] = canonical;
                                            }
                                            node.RoleId = canonical;
                                        }
                                    }
                                    break;
                                default:
                                    jsonReader.Skip();
                                    break;
                            }
                        }

                        node.NextDialogIds = nextList.Count > 0 ? nextList.ToArray() : Array.Empty<long>();

                        if (node.ContentHash != 0) texts.TryAdd(node.ContentHash, null);
                        _dialogGraph[dialogId] = node;
                    }
                }
            }
            Logger.Log.Info($"Loaded {_dialogGraph.Count:N0} dialog nodes");
        }

        private static void LoadNpcNames(string path, List<(string Id, ulong Name)> speakers,
            Dictionary<ulong, string> texts, FileProtectionHelper protectionHelper)
        {
            using (var stream = protectionHelper != null
                ? protectionHelper.OpenForReading(path)
                : (Stream)File.OpenRead(path))
            using (var jsonReader = new Utf8StreamJsonReader(stream, leaveOpen: true))
            {
                jsonReader.Read();
                while (jsonReader.Read())
                {
                    if (jsonReader.TokenType == JsonTokenType.PropertyName)
                    {
                        string npcId = jsonReader.GetString();
                        jsonReader.Read();
                        ulong nameHash = jsonReader.GetUInt64();
                        texts.TryAdd(nameHash, null);
                        speakers.Add((npcId, nameHash));
                    }
                }
            }
        }

        private void LoadTalkIndex(string path, FileProtectionHelper protectionHelper = null)
        {
            _talkIndex = new Dictionary<long, TalkNode>();
            using (var stream = protectionHelper != null
                ? protectionHelper.OpenForReading(path)
                : (Stream)File.OpenRead(path))
            using (var jsonReader = new Utf8StreamJsonReader(stream, leaveOpen: true))
            {
                jsonReader.Read();
                while (jsonReader.Read())
                {
                    if (jsonReader.TokenType == JsonTokenType.PropertyName)
                    {
                        string idStr = jsonReader.GetString();
                        if (!long.TryParse(idStr, out long talkId))
                        {
                            jsonReader.Skip();
                            continue;
                        }

                        jsonReader.Read();
                        var node = new TalkNode();
                        var nextList = new List<long>();

                        while (jsonReader.Read() && jsonReader.TokenType != JsonTokenType.EndObject)
                        {
                            if (jsonReader.TokenType != JsonTokenType.PropertyName) continue;
                            string prop = jsonReader.GetString();
                            jsonReader.Read();

                            switch (prop)
                            {
                                case "init":
                                    node.InitDialog = jsonReader.GetInt64();
                                    break;
                                case "quest":
                                    node.QuestId = jsonReader.GetInt64();
                                    break;
                                case "next":
                                    if (jsonReader.TokenType == JsonTokenType.StartArray)
                                    {
                                        while (jsonReader.Read() && jsonReader.TokenType != JsonTokenType.EndArray)
                                        {
                                            if (jsonReader.HasValue)
                                                nextList.Add(jsonReader.GetInt64());
                                        }
                                    }
                                    break;
                                default:
                                    jsonReader.Skip();
                                    break;
                            }
                        }

                        node.NextTalks = nextList.Count > 0 ? nextList.ToArray() : Array.Empty<long>();
                        _talkIndex[talkId] = node;
                    }
                }
            }
        }

        private void LoadQuestInfo(string path,
            Dictionary<ulong, string> texts,
            FileProtectionHelper protectionHelper = null)
        {
            _questInfo = new Dictionary<long, QuestInfoEntry>();
            using (var stream = protectionHelper != null
                ? protectionHelper.OpenForReading(path)
                : (Stream)File.OpenRead(path))
            using (var jsonReader = new Utf8StreamJsonReader(stream, leaveOpen: true))
            {
                jsonReader.Read();
                while (jsonReader.Read())
                {
                    if (jsonReader.TokenType == JsonTokenType.PropertyName)
                    {
                        string idStr = jsonReader.GetString();
                        if (!long.TryParse(idStr, out long questId))
                        {
                            jsonReader.Skip();
                            continue;
                        }

                        jsonReader.Read();
                        ulong titleHash = 0;
                        string questType = "";

                        while (jsonReader.Read() && jsonReader.TokenType != JsonTokenType.EndObject)
                        {
                            if (jsonReader.TokenType != JsonTokenType.PropertyName) continue;
                            string prop = jsonReader.GetString();
                            jsonReader.Read();

                            switch (prop)
                            {
                                case "title":
                                    titleHash = jsonReader.GetUInt64();
                                    break;
                                case "type":
                                    questType = jsonReader.GetString() ?? "";
                                    break;
                                default:
                                    jsonReader.Skip();
                                    break;
                            }
                        }

                        if (titleHash != 0)
                        {
                            texts.TryAdd(titleHash, null);
                            _questInfo[questId] = new QuestInfoEntry
                            {
                                TitleHash = titleHash,
                                QuestType = questType,
                            };
                        }
                    }
                }
            }
            Logger.Log.Info($"Loaded {_questInfo.Count:N0} quest info entries");
        }

        private void BuildNpcNameReverseIndex()
        {
            _npcNameToRoleIds = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            _speakerNames = new HashSet<string>(StringComparer.Ordinal);
            if (_npcNames == null) return;

            foreach (var kv in _npcNames)
            {
                string roleId = kv.Key;
                string fullName = kv.Value.Name;
                if (string.IsNullOrEmpty(fullName)) continue;

                string normFull = OptimizedMatcher.NormalizeInput(fullName, true);
                if (normFull.Length > 0) _speakerNames.Add(normFull);

                // OCR often loses the title suffix, so index the first name separately.
                string normFirst = ExtractNpcFirstName(fullName);
                if (string.IsNullOrEmpty(normFirst)) continue;

                if (!_npcNameToRoleIds.TryGetValue(normFirst, out var list))
                {
                    list = new List<string>();
                    _npcNameToRoleIds[normFirst] = list;
                }
                if (!list.Contains(roleId))
                    list.Add(roleId);
            }
            Logger.Log.Info($"Built NPC name reverse index: {_npcNameToRoleIds.Count} unique names");
        }

        private bool TryGetTalkOf(long node, out TalkNode talk)
        {
            talk = default;
            return _dialogGraph.TryGetValue(node, out var line) && line.TalkId != 0 && _talkIndex.TryGetValue(line.TalkId, out talk);
        }

        private void MarkTalks()
        {
            if (_talkIndex == null) return;
            var visited = new HashSet<long>();
            foreach (var (talkId, talk) in _talkIndex)
            {
                visited.Clear();
                for (long current = talk.InitDialog; current != 0 && visited.Add(current);)
                {
                    ref var node = ref CollectionsMarshal.GetValueRefOrNullRef(_dialogGraph, current);
                    if (System.Runtime.CompilerServices.Unsafe.IsNullRef(ref node)) break;
                    if (node.TalkId != 0 && _talkIndex[node.TalkId].QuestId != talk.QuestId) _nodesOfManyQuests.Add(current);
                    node.TalkId = talkId;
                    current = node.NextDialogIds.Length > 0 ? node.NextDialogIds[0] : 0;
                }
            }
        }

        private void BuildTextToDialogIndex()
        {
            var lines = new LineNodes.Builder(_dialogGraph.Count);
            _npcToDialogIds = new Dictionary<string, List<long>>();

            foreach (var kv in _dialogGraph)
            {
                string enText = kv.Value.EnText;
                if (string.IsNullOrEmpty(enText)) continue;

                string normalized = OptimizedMatcher.NormalizeInput(enText, true);
                if (string.IsNullOrEmpty(normalized)) continue;

                if (PackKeyText.MayDiffer(enText))
                {
                    string packKey = OptimizedMatcher.NormalizeInput(PackKeyText.Clean(enText), true);
                    if (packKey.Length > 0 && packKey != normalized) lines.Add(packKey, kv.Key);
                }
                lines.Add(normalized, kv.Key);

                string npcId = kv.Value.RoleId;
                if (!string.IsNullOrEmpty(npcId))
                {
                    if (!_npcToDialogIds.TryGetValue(npcId, out var npcList))
                    {
                        npcList = new List<long>();
                        _npcToDialogIds[npcId] = npcList;
                    }
                    npcList.Add(kv.Key);
                }
            }
            _textToDialogIds = lines.Build();
        }

        private void PopulateHotCache(long dialogId, Dictionary<string, string> translationDict, int depth)
        {
            if (depth <= 0 || !_dialogGraph.TryGetValue(dialogId, out var node))
                return;

            // Check the cap here too. Terminal nodes bypass the
            // successor loop and can still enter another talk.
            if (_chainCache.Count >= MAX_CHAIN_CACHE)
                return;

            long[] nextIds = GetNextNodeIds(dialogId) ?? Array.Empty<long>();
            foreach (long nextId in nextIds)
            {
                if (_chainCache.Count >= MAX_CHAIN_CACHE)
                    return;

                if (!_dialogGraph.TryGetValue(nextId, out var nextNode))
                    continue;

                if (string.IsNullOrEmpty(nextNode.EnText))
                    continue;

                string enText = PackLine(nextNode.EnText, translationDict, out string translation);
                string normalized = OptimizedMatcher.NormalizeInput(enText, true);
                if (string.IsNullOrEmpty(normalized) || _chainCache.ContainsKey(normalized))
                    continue;

                if (!string.IsNullOrEmpty(translation))
                {
                    _chainCache[normalized] = new HotCacheEntry
                    {
                        Translation = translation,
                        DialogId = nextId,
                        OriginalEnText = enText,
                    };
                }

                PopulateHotCache(nextId, translationDict, depth - 1);
            }

            if (nextIds.Length == 0 && _talkIndex != null)
            {
                if (TryGetTalkOf(dialogId, out var talk))
                {
                    foreach (long nextTalkId in talk.NextTalks)
                    {
                        if (_talkIndex.TryGetValue(nextTalkId, out var nextTalk))
                        {
                            // Always decrease depth across talks. Genshin has 194 talks in cycles, including 1010046 and 1010043.
                            // Resetting depth can cause a fatal stack overflow before a crash is logged.
                            PopulateHotCache(nextTalk.InitDialog, translationDict, depth - 1);
                        }
                    }
                }
            }
        }

        private static int QuickEditDistance(string s, string t, int maxDist)
        {
            int sLen = s.Length;
            int tLen = t.Length;
            if (Math.Abs(sLen - tLen) >= maxDist) return maxDist;
            if (sLen == 0) return tLen;
            if (tLen == 0) return sLen;

            if (sLen > tLen)
            {
                var tmp = s; s = t; t = tmp;
                var tmpLen = sLen; sLen = tLen; tLen = tmpLen;
            }

            var prev = new int[sLen + 1];
            var curr = new int[sLen + 1];

            for (int i = 0; i <= sLen; i++) prev[i] = i;

            for (int j = 1; j <= tLen; j++)
            {
                curr[0] = j;
                int minInRow = j;
                for (int i = 1; i <= sLen; i++)
                {
                    int cost = s[i - 1] == t[j - 1] ? 0 : 1;
                    int d1 = curr[i - 1] + 1;
                    int d2 = prev[i] + 1;
                    int d3 = prev[i - 1] + cost;
                    int d = d1 < d2 ? d1 : d2;
                    if (d3 < d) d = d3;
                    curr[i] = d;
                    if (d < minInRow) minInRow = d;
                }
                if (minInRow >= maxDist) return maxDist;
                var swap = prev; prev = curr; curr = swap;
            }

            return prev[sLen];
        }

        public List<PredictionResult> GetNpcCachePredictions()
        {
            var results = new List<PredictionResult>();
            // An empty cache must not trigger graph loading.
            if (!_isFullyLoaded) return results;

            lock (_lock)
            {
                foreach (var entry in _npcCache.Values)
                {
                    if (!string.IsNullOrEmpty(entry.OriginalEnText) &&
                        !string.IsNullOrEmpty(entry.Translation))
                    {
                        results.Add(new PredictionResult
                        {
                            EnText = entry.OriginalEnText,
                            Translation = entry.Translation,
                        });
                    }
                }
                foreach (var entry in _chainCache.Values)
                {
                    if (!string.IsNullOrEmpty(entry.OriginalEnText) &&
                        !string.IsNullOrEmpty(entry.Translation))
                    {
                        results.Add(new PredictionResult
                        {
                            EnText = entry.OriginalEnText,
                            Translation = entry.Translation,
                        });
                    }
                }
            }

            return results;
        }
    }
}
