using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GI_Subtitles.Services.Security;

namespace GI_Subtitles.Services.Translation
{
    public struct PredictionResult
    {
        /// <summary>
        /// A prediction can lack a translation even when the English line exists.
        /// </summary>
        public string Translation;

        public string EnText;
    }

    /// <summary>
    /// Choices retain the pack key and its normalized form.
    /// Polish is null when the pack lacks the line.
    /// </summary>
    public readonly record struct AnswerCandidate(long NodeId, string EnText, string Normalized, string Translation);

    public enum DialoguePrepareFailure
    {
        None = 0,

        /// <summary>
        /// A key change or tampering can fail authentication. Fetch a fresh bundle.
        /// </summary>
        StaleMachineBoundFile,

        /// <summary>
        /// A truncated or zero-filled header permits one repair per published bundle.
        /// </summary>
        DamagedFile,

        Other,
    }

    public interface IGameDialogueContext
    {
        /// <summary>
        /// Safe to read across threads. Preparation can succeed before the graph is resident.
        /// </summary>
        bool IsLoaded { get; }

        DialoguePrepareFailure LastPrepareFailure { get; }

        /// <summary>
        /// Concurrent increments can be lost. Hit and miss counts are for diagnostics only.
        /// </summary>
        int HotCacheHits { get; }

        int HotCacheMisses { get; }

        bool HasSingleChainPrediction { get; }

        /// <summary>
        /// Accept protected or plain graph files.
        /// Share identical strings with the loaded subtitle pack.
        /// </summary>
        void Load(string dataDir, string textMapEnPath,
            IProgress<(int percent, string message)> progress = null,
            FileProtectionHelper protectionHelper = null,
            Dictionary<string, string> pack = null);

        /// <summary>
        /// Warm up once per load on a pool thread to keep parsing off the UI thread.
        /// Concurrent matches wait for completion.
        /// </summary>
        Task WarmUpAsync() => Task.CompletedTask;

        /// <summary>Never advance the chain on a partial typewriter match.</summary>
        string TryHotCacheMatch(string normalizedInput, out string matchedKey, out bool isPartialMatch);

        long FindNodeByText(string enText, string npcFilter = null);

        /// <summary>
        /// Dialogue and speaker queries return false until the graph is resident.
        /// </summary>
        bool CanVouchForLines { get; }

        /// <summary>Accept both raw lines and cleaned pack keys.</summary>
        bool IsDialogueLine(string enText);

        bool IsKnownSpeaker(string detectedNpcName);

        /// <summary>
        /// Compare the whole normalized speaker name. A matching first word is insufficient.
        /// </summary>
        bool IsSpeakerName(string text) => false;

        bool SaysLine(string detectedNpcName, string enText) => false;

        /// <summary>
        /// Require a continuation of this conversation, beyond a
        /// line the same speaker could say elsewhere.
        /// </summary>
        bool IsPredictedLine(string packKey) => false;

        void SetCurrentDialog(long dialogId, Dictionary<string, string> translationDict);

        /// <summary>
        /// Preload on name detection so the cache is ready before the body arrives.
        /// </summary>
        void PreloadForNpc(string detectedNpcName, Dictionary<string, string> translationDict);

        void OnTextMatched(string matchedEnText, string detectedNpcName,
            Dictionary<string, string> translationDict);

        void Reset();

        PredictionResult? GetSingleChainPrediction();

        /// <summary>
        /// Use exact option roles because prefixes can match menu entries.
        /// Never trigger loading for an answer read.
        /// </summary>
        IReadOnlyList<AnswerCandidate> GetAnswerCandidates(IReadOnlyList<string> optionRoles,
            Dictionary<string, string> translationDict) => Array.Empty<AnswerCandidate>();

        /// <summary>
        /// A matching option may come from anywhere in the
        /// graph, even outside the current chain.
        /// </summary>
        IReadOnlyList<AnswerCandidate> GetOptionLinesByText(string rowText, IReadOnlyList<string> optionRoles,
            Dictionary<string, string> translationDict) => Array.Empty<AnswerCandidate>();

        List<PredictionResult> GetNpcCachePredictions();

        (string title, string type)? GetCurrentQuestInfo();

        /// <summary>
        /// To avoid spoilers, require two distinct lines exclusive to one quest in the past hour, no intervening evidence
        /// of another quest and a unique English title.
        /// </summary>
        string GetPlayedQuestTitle(DateTime nowUtc) => null;

        string GetTranslatedQuestTitle(Dictionary<string, string> translationDict);
    }
}
