using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GI_Subtitles.Services.Security;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>
    /// Result of a dialogue-graph prediction. Returned from
    /// <see cref="IGameDialogueContext.GetSingleChainPrediction"/>,
    /// <see cref="IGameDialogueContext.GetPredictedAnswers"/>, and
    /// <see cref="IGameDialogueContext.GetNpcCachePredictions"/>.
    ///
    /// Moved out of the engine in the 2026-04-17 refactor that split
    /// DialogueContextEngine into an interface + strategy-driven base,
    /// so strategies and call sites alike can hold this shape without
    /// depending on a specific concrete engine class.
    /// </summary>
    public struct PredictionResult
    {
        /// <summary>Target-language translation. May be null when the
        /// translation dict has no entry for <see cref="EnText"/>.</summary>
        public string Translation;

        /// <summary>English source line (as stored in TextMapEN).</summary>
        public string EnText;
    }

    /// <summary>
    /// A line of the dialogue graph that a player's choice on screen may be: its node, its text as the pack keys it
    /// (<see cref="PackKeyText"/>), that text normalised for matching, and its Polish (null when the pack has none).
    /// </summary>
    public readonly record struct AnswerCandidate(long NodeId, string EnText, string Normalized, string Translation);

    /// <summary>Why the last <see cref="IGameDialogueContext.Load"/> left the engine unloaded.</summary>
    public enum DialoguePrepareFailure
    {
        /// <summary>No failure recorded: prepared, or not loaded yet.</summary>
        None = 0,

        /// <summary>A machine-bound bundle file failed HMAC (another device key, or tampered).
        /// Re-downloading the bundle fixes it.</summary>
        StaleMachineBoundFile,

        /// <summary>A bundle file is no protected file any more (zeros after a power cut, a cut-off header).
        /// Re-downloading the bundle fixes it, once per published bundle.</summary>
        DamagedFile,

        /// <summary>Any other refusal: game mismatch, corrupt sidecar, unexpected error.</summary>
        Other,
    }

    /// <summary>
    /// Game-agnostic public contract for the dialogue prediction engine.
    /// Consumers (MainWindow, SettingsWindow, AnswerTranslationService)
    /// talk to this interface — not to a concrete engine class — so that
    /// per-game implementations (Genshin, HSR, future titles) can be
    /// swapped in via <see cref="GameDialogueContextFactory"/>.
    /// </summary>
    public interface IGameDialogueContext
    {
        /// <summary>True once <see cref="Load"/> has successfully populated
        /// the dialogue graph and auxiliary indexes. Volatile: read safely
        /// from any thread.</summary>
        bool IsLoaded { get; }

        /// <summary>Why the last <see cref="Load"/> left <see cref="IsLoaded"/> false;
        /// <see cref="DialoguePrepareFailure.None"/> when it succeeded.</summary>
        DialoguePrepareFailure LastPrepareFailure { get; }

        /// <summary>Total hot-cache hits since construction. Diagnostic only;
        /// surfaced on the Dashboard via <see cref="GetStats"/>. Increments
        /// are racy under contention — last-write-wins may drop counts.
        /// Safe for hit-rate ratios, unsafe as a precise accounting signal.</summary>
        int HotCacheHits { get; }

        /// <summary>Total hot-cache misses since construction. Racy under
        /// contention — see <see cref="HotCacheHits"/>. Do NOT drive behavior
        /// decisions from this value; diagnostic only.</summary>
        int HotCacheMisses { get; }

        /// <summary>True when the graph shows exactly one immediate next line
        /// from the active node — enables the chain-prediction UI path.</summary>
        bool HasSingleChainPrediction { get; }

        /// <summary>
        /// Load preprocessed dialogue graph files from <paramref name="dataDir"/>.
        /// Downloads / rebuilds via <see cref="DialogGraphDownloader"/> when the
        /// graph is missing (legacy fallback). Accepts encrypted .gisub or plain
        /// .json transparently via <paramref name="protectionHelper"/>.
        /// </summary>
        void Load(string dataDir, string textMapEnPath,
            IProgress<(int percent, string message)> progress = null,
            FileProtectionHelper protectionHelper = null);

        /// <summary>Start materialising the dialogue graph on a pool thread, so the first matched line
        /// does not pay for it on the UI thread. Once per Load; already complete when there is nothing to
        /// load. A hot-path call made meanwhile waits only for the rest of the load.</summary>
        Task WarmUpAsync() => Task.CompletedTask;

        /// <summary>Fast-path hot cache lookup. Returns the translation for a
        /// known next-line prediction, or null when the input doesn't resolve.
        /// <paramref name="isPartialMatch"/> is true for typewriter-prefix hits
        /// — callers must NOT advance chain state on partials.</summary>
        string TryHotCacheMatch(string normalizedInput, out string matchedKey, out bool isPartialMatch);

        /// <summary>Resolve a dialogue node id from raw English text. Diagnostic
        /// / test-support path; runtime code goes through the regular pipeline.</summary>
        long FindNodeByText(string enText, string npcFilter = null);

        /// <summary>The dialogue graph is loaded, so <see cref="IsDialogueLine"/> and <see cref="IsKnownSpeaker"/> can answer.</summary>
        bool CanVouchForLines { get; }

        /// <summary>The English line, raw or as the pack keys it (PackKeyText), is a node of the dialogue graph (any speaker). False before the graph loads.</summary>
        bool IsDialogueLine(string enText);

        /// <summary>The detected speaker name is a speaker the dialogue data knows. False before it loads.</summary>
        bool IsKnownSpeaker(string detectedNpcName);

        /// <summary>The text is a speaker's whole name as the dialogue data has it, compared the way the matcher
        /// normalises text (the quoted <c>"Job Rusher"</c> is <c>Job Rusher</c>), never by its first word. False before it loads.</summary>
        bool IsSpeakerName(string text) => false;

        /// <summary>The dialogue data has the line, raw or as the pack keys it, in this speaker's mouth. False before it loads.</summary>
        bool SaysLine(string detectedNpcName, string enText) => false;

        /// <summary>The pack line is one the conversation so far leads to, not only one its speaker can say. False before it loads.</summary>
        bool IsPredictedLine(string packKey) => false;

        /// <summary>Explicitly set the active node and populate predictions from
        /// its successors. Used by tests and integrations with custom node
        /// resolution.</summary>
        void SetCurrentDialog(long dialogId, Dictionary<string, string> translationDict);

        /// <summary>Preload the NPC-wide hot cache tier as soon as the NPC name
        /// is detected via HSV color — well before OCR finishes the body line.</summary>
        void PreloadForNpc(string detectedNpcName, Dictionary<string, string> translationDict);

        /// <summary>Advance chain state after a confirmed full-line match.
        /// Updates <see cref="HasSingleChainPrediction"/> and the chain hot cache.</summary>
        void OnTextMatched(string matchedEnText, string detectedNpcName,
            Dictionary<string, string> translationDict);

        /// <summary>Clear all runtime chain/NPC state at conversation end.</summary>
        void Reset();

        /// <summary>Immediate next-line prediction when the graph has a single
        /// forward edge. Null when the next-count is not 1.</summary>
        PredictionResult? GetSingleChainPrediction();

        /// <summary>All immediate next-line predictions — used for player answer
        /// translation via <see cref="AnswerTranslationService"/>.</summary>
        List<PredictionResult> GetPredictedAnswers(Dictionary<string, string> translationDict);

        /// <summary>The active line's successors whose role is one of <paramref name="optionRoles"/> (exact, never a
        /// prefix): the options the graph expects on screen now. Empty before the graph has loaded; never loads it.</summary>
        IReadOnlyList<AnswerCandidate> GetAnswerCandidates(IReadOnlyList<string> optionRoles,
            Dictionary<string, string> translationDict) => Array.Empty<AnswerCandidate>();

        /// <summary>Every graph line with one of <paramref name="optionRoles"/> whose normalised text equals
        /// <paramref name="rowText"/>'s, wherever it is in the graph. Empty before the graph has loaded.</summary>
        IReadOnlyList<AnswerCandidate> GetOptionLinesByText(string rowText, IReadOnlyList<string> optionRoles,
            Dictionary<string, string> translationDict) => Array.Empty<AnswerCandidate>();

        /// <summary>All current NPC-cache + chain-cache entries. Fallback source
        /// for answer matching when graph predictions don't cover the options.</summary>
        List<PredictionResult> GetNpcCachePredictions();

        /// <summary>(title, type) for the quest that owns the active dialog line,
        /// or null when no quest is associated.</summary>
        (string title, string type)? GetCurrentQuestInfo();

        /// <summary>The English title of the quest the player is in, for something a wrong quest would spoil: two different
        /// lines of the last hour that only this quest has, none of another quest between them, and a title no other quest
        /// shares. Null when any of that is missing.</summary>
        string GetPlayedQuestTitle(DateTime nowUtc) => null;

        /// <summary>Same as <see cref="GetCurrentQuestInfo"/> but the title is
        /// translated via <paramref name="translationDict"/> when available.</summary>
        string GetTranslatedQuestTitle(Dictionary<string, string> translationDict);

        /// <summary>Single-line diagnostic: hit rate + chain/NPC cache sizes.</summary>
        string GetStats();
    }
}
