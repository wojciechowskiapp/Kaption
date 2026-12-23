using System;
using System.Collections.Generic;
using GI_Subtitles.Core.Cache;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>
    /// Which stage produced a resolution. Ordered cheapest-first, matching the
    /// order the cascade tries them.
    /// </summary>
    public enum ResolutionSource
    {
        None = 0,
        MemoCache,
        HotCache,
        Matcher,
        MatcherHeaderSeparated,
        /// <summary>The matcher found a key, but nothing says the read is dialogue (map, menu, item text).</summary>
        NotDialogue,
    }

    /// <summary>
    /// What should be displayed for one OCR read, and how it was arrived at.
    /// </summary>
    public struct SubtitleResolution
    {
        public string Result;
        public string Key;
        public string Header;
        public string Content;
        public ResolutionSource Source;
        public bool IsPartial;
        public bool ChainAdvanced;

        public bool HasContent => !string.IsNullOrEmpty(Content);
    }

    /// <summary>
    /// Turns an OCR read into the text to display, via the hot-cache then
    /// matcher cascade, and advances dialogue chain state on a confirmed match.
    ///
    /// <para>Lifted out of <c>MainWindow.UpdateText</c> so the decision is
    /// separable from the rendering. The benchmark harness drives this class
    /// directly over recorded OCR output, so prediction quality and hot-cache
    /// behaviour are measurable without a running game or a WPF window.</para>
    ///
    /// <para>Not thread-safe: it owns a memo cache and mutates engine chain
    /// state. The app calls it on the UI thread; the harness calls it serially.</para>
    /// </summary>
    public sealed class SubtitleResolver
    {
        private sealed class MemoEntry
        {
            public string Result;
            public string Key;
            public string Header;
            public string Content;
            public string Speaker;
        }

        private readonly LRUCache<(string Text, string Npc), MemoEntry> _memo;
        private OptimizedMatcher _memoMatcher;
        private IGameDialogueContext _memoContext;
        private Dictionary<string, string> _memoDictionary;
        private bool _memoContextLoaded;
        private string _lastConfirmedKey;
        private string _lastConfirmedNpc;

        /// <summary>
        /// Paint a matcher hit only when the dialogue data vouches for it: the key is a graph line, or a speaker the
        /// data knows says something that reads as speech. Map labels, menus and item text are TextMap keys too.
        /// Per game (<c>GameRegionProfile.RequiresDialogueEvidence</c>); without a loaded graph nothing is filtered.
        /// </summary>
        public bool RequireDialogueEvidence { get; set; }

        public SubtitleResolver(int memoCapacity = 100)
        {
            _memo = new LRUCache<(string Text, string Npc), MemoEntry>(memoCapacity);
        }

        public void ClearCache()
        {
            _memo.Clear();
            _memoMatcher = null;
            _memoContext = null;
            _memoDictionary = null;
            _memoContextLoaded = false;
            _lastConfirmedKey = null;
            _lastConfirmedNpc = null;
        }

        public SubtitleResolution Resolve(
            string ocrText,
            string detectedNpcName,
            IGameDialogueContext contextEngine,
            OptimizedMatcher matcher,
            Dictionary<string, string> contentDict)
        {
            // A language/game/pack reload replaces these objects. Memoized text
            // belongs to that translation stack, not to the lifetime of the UI. A context that finishes loading
            // can now refuse hits remembered before it could (speaker rows, dialogue evidence).
            if (matcher?.LocalExactOnly == true) contextEngine = null;
            bool contextLoaded = contextEngine?.IsLoaded == true;
            if (!ReferenceEquals(matcher, _memoMatcher) ||
                !ReferenceEquals(contextEngine, _memoContext) ||
                !ReferenceEquals(contentDict, _memoDictionary) ||
                contextLoaded != _memoContextLoaded)
            {
                ClearCache();
                _memoMatcher = matcher;
                _memoContext = contextEngine;
                _memoDictionary = contentDict;
                _memoContextLoaded = contextLoaded;
            }

            if (matcher == null)
            {
                Logger.Log.Warn("Matcher not loaded yet, skipping translation");
                return default;
            }

            detectedNpcName ??= "";
            var memoKey = (ocrText ?? "", detectedNpcName);
            if (_memo.TryGetValue(memoKey, out MemoEntry cached) && !string.IsNullOrEmpty(cached.Content))
            {
                return new SubtitleResolution
                {
                    Result = cached.Result,
                    Key = cached.Key,
                    Header = cached.Header,
                    Content = cached.Content,
                    Source = ResolutionSource.MemoCache,
                    ChainAdvanced = ConfirmMatch(cached.Key, cached.Speaker, contextEngine, contentDict),
                };
            }

            if (!string.IsNullOrEmpty(detectedNpcName) && contextEngine?.IsLoaded == true)
            {
                try
                {
                    contextEngine.PreloadForNpc(detectedNpcName, contentDict);
                }
                catch (Exception preEx)
                {
                    // Error lines reach crash reports: the game's text goes only into a Debug line.
                    Logger.Log.Error($"PreloadForNpc threw for a {detectedNpcName.Length}-character name: {preEx}");
                    if (Logger.IsDebugEnabled) Logger.Log.Debug($"PreloadForNpc threw for \"{detectedNpcName}\"");
                }
            }

            string key = "";
            string header = "";
            string content = "";
            bool isPartialMatch = false;
            bool matcherFailed = false;
            var source = ResolutionSource.None;

            // A short reply under its speaker ("Perlica" / "Yes."): rows of about one width, which the classifier
            // returns as one text. A remembered miss was already tried.
            string speaker = detectedNpcName;
            if (cached == null && speaker.Length == 0 && contextEngine?.IsLoaded == true &&
                TryMatchUnderSpeakerRow(ocrText, matcher, contextEngine, out string rowSpeaker, out content, out key, out isPartialMatch))
            {
                speaker = rowSpeaker;
                source = ResolutionSource.MatcherHeaderSeparated;
            }

            if (source == ResolutionSource.None && contextEngine?.IsLoaded == true)
            {
                try
                {
                    string normalized = OptimizedMatcher.NormalizeInput(ocrText, matcher.isEng);
                    string hotResult = contextEngine.TryHotCacheMatch(normalized, out string hotKey, out isPartialMatch);
                    if (hotResult != null)
                    {
                        header = "";
                        content = hotResult;
                        key = hotKey;
                        source = ResolutionSource.HotCache;
                        if (Logger.IsDebugEnabled)
                        {
                            Logger.Log.Debug($"HOT CACHE {(isPartialMatch ? "PREFIX" : "HIT")} for \"{ocrText}\": \"{content}\"");
                        }
                    }
                }
                catch (Exception hotEx)
                {
                    Logger.Log.Error($"TryHotCacheMatch threw for a {ocrText?.Length ?? 0}-character read: {hotEx}");
                    if (Logger.IsDebugEnabled) Logger.Log.Debug($"TryHotCacheMatch threw for \"{ocrText}\"");
                    source = ResolutionSource.None;
                }
            }

            // A previous global miss is still valid for this immutable matcher,
            // but the hot cache above may have acquired new conversation data.
            if (source != ResolutionSource.HotCache && cached != null)
            {
                return new SubtitleResolution
                {
                    Result = cached.Result,
                    Key = cached.Key,
                    Header = cached.Header,
                    Content = cached.Content,
                    Source = ResolutionSource.MemoCache,
                };
            }

            if (source == ResolutionSource.None)
            {
                if (!string.IsNullOrEmpty(detectedNpcName))
                {
                    header = "";
                    try
                    {
                        content = matcher.FindClosestMatch(ocrText, out key, out isPartialMatch) ?? "";
                    }
                    catch (Exception matchEx)
                    {
                        Logger.Log.Error($"FindClosestMatch threw for a {ocrText?.Length ?? 0}-character read: {matchEx}");
                        if (Logger.IsDebugEnabled) Logger.Log.Debug($"FindClosestMatch threw for \"{ocrText}\"");
                        content = "";
                        key = "";
                        matcherFailed = true;
                    }
                    source = ResolutionSource.Matcher;
                    if (Logger.IsDebugEnabled)
                    {
                        Logger.Log.Debug($"Color-detected NPC=\"{detectedNpcName}\" (discarded), body match for \"{ocrText}\": content=\"{content}\"");
                    }
                }
                else
                {
                    try
                    {
                        var matchResult = matcher.FindMatchWithHeaderSeparated(ocrText, out key);
                        header = "";
                        content = matchResult.Content ?? "";
                        isPartialMatch = matchResult.IsPartial;
                    }
                    catch (Exception matchEx)
                    {
                        Logger.Log.Error($"FindMatchWithHeaderSeparated threw for a {ocrText?.Length ?? 0}-character read: {matchEx}");
                        if (Logger.IsDebugEnabled) Logger.Log.Debug($"FindMatchWithHeaderSeparated threw for \"{ocrText}\"");
                        content = "";
                        key = "";
                        matcherFailed = true;
                    }
                    source = ResolutionSource.MatcherHeaderSeparated;
                }
            }

            if (key == null) key = "";

            // A name row the classifier left in the body while the line under it is still typing: the pack holds
            // the name as a key, and the matcher takes a key that fills the read's first row. Not a line.
            if (source != ResolutionSource.HotCache && content.Length > 0 && contextEngine?.IsLoaded == true &&
                IsSpeakerRow(ocrText, key, speaker, matcher.isEng, contextEngine))
            {
                if (Logger.IsDebugEnabled)
                    Logger.Log.Debug($"Speaker row, not painted: \"{ocrText}\" -> \"{key}\"");
                content = "";
                header = "";
                key = "";
                isPartialMatch = false;
                source = ResolutionSource.NotDialogue;
            }

            if (RequireDialogueEvidence && source != ResolutionSource.HotCache && content.Length > 0 &&
                contextEngine?.IsLoaded == true && !HasDialogueEvidence(key, speaker, contextEngine))
            {
                if (Logger.IsDebugEnabled)
                    Logger.Log.Debug($"Not dialogue, not painted: \"{ocrText}\" -> \"{key}\"");
                content = "";
                header = "";
                key = "";
                isPartialMatch = false;
                source = ResolutionSource.NotDialogue;
            }

            string res = string.IsNullOrEmpty(header) ? content : (header + "\n\n" + content);

            bool chainAdvanced = !isPartialMatch &&
                ConfirmMatch(key, speaker, contextEngine, contentDict);

            if (Logger.IsDebugEnabled)
            {
                Logger.Log.Debug($"Convert ocrResult for {ocrText}: header={header}, content={content}, key={key}");
            }

            // Predictions must be reconsidered against the live context. Cache
            // successful full matches and global misses; retry failures. A miss
            // is only consulted AFTER the hot cache on subsequent UI ticks.
            if (!isPartialMatch && !matcherFailed)
            {
                _memo[memoKey] = new MemoEntry
                {
                    Result = res,
                    Key = key,
                    Header = header,
                    Content = content,
                    Speaker = speaker,
                };
            }

            return new SubtitleResolution
            {
                Result = res,
                Key = key,
                Header = header,
                Content = content,
                Source = source,
                IsPartial = isPartialMatch,
                ChainAdvanced = chainAdvanced,
            };
        }

        /// <summary>
        /// Matches the rows under a first row that is a speaker's whole name, stricter than the matcher: a finished
        /// sentence must be the whole line, an unfinished one the start of a single line, and the hit must be a line
        /// someone says, not a label under a character's name. Measured on Endfield with 3,000 short lines the pack does
        /// not hold: the matcher's own tolerance would paint a wrong line for 696 more of them, this for 8.
        /// </summary>
        private static bool TryMatchUnderSpeakerRow(string ocrText, OptimizedMatcher matcher, IGameDialogueContext context,
            out string speaker, out string content, out string key, out bool isPartial)
        {
            speaker = content = key = "";
            isPartial = false;
            int end = ocrText?.IndexOf('\n') ?? -1;
            if (end <= 0) return false;
            try
            {
                string first = ocrText.Substring(0, end).Trim();
                string body = ocrText.Substring(end + 1).Trim();
                // Short replies only: FindMatchWithHeaderSeparated splits a longer row off already, and a long line the
                // pack does not hold would be searched twice.
                if (body.Length > first.Length * 2) return false;
                // "Perlica!" above a choice list is a line, and the rows under it are the choices.
                if (first.Length == 0 || body.Length == 0 || first[^1] is '.' or '!' or '?' or '…' or ',' ||
                    !context.IsSpeakerName(first))
                    return false;

                string value = matcher.FindClosestMatch(body, out string hit, out bool partial);
                if (string.IsNullOrEmpty(value) || string.IsNullOrEmpty(hit) ||
                    !(ReadsAsSpeech(hit) || context.IsDialogueLine(hit)))
                    return false;
                string read = OptimizedMatcher.NormalizeInput(body, matcher.isEng);
                string line = OptimizedMatcher.NormalizeInput(hit, matcher.isEng);
                int misreads = read.Length / 8;
                bool whole = ReadsAsSpeech(body) &&
                    OcrWeightedDistance.Calculate(read.AsSpan(), line.AsSpan(), misreads + 1) <= misreads;
                bool starts = partial && body[^1] is not ('.' or '!' or '?' or '…') &&
                    line.StartsWith(read, StringComparison.Ordinal);
                if (!whole && !starts) return false;

                speaker = first;
                content = value;
                key = hit;
                isPartial = !whole;
                return true;
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Match under a speaker row failed for a {ocrText.Length}-character read: {ex.Message}");
                return false;
            }
        }

        private static bool HasDialogueEvidence(string key, string npc, IGameDialogueContext context)
        {
            try
            {
                if (!context.CanVouchForLines) return true;
                return context.IsDialogueLine(key) ||
                       (context.IsKnownSpeaker(npc) && ReadsAsSpeech(key) &&
                        !string.Equals(key.Trim(), npc.Trim(), StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Dialogue evidence check failed for \"{key}\": {ex.Message}");
                return true;
            }
        }

        /// <summary>
        /// The key fills only the first row of a read with more rows under it, and is a speaker's whole name. A name
        /// said as a line of its own ("Perlica!") is one row, and a line above a choice list is no name. When the
        /// classifier already split a known speaker off, the first row is speech.
        /// </summary>
        private static bool IsSpeakerRow(string ocrText, string key, string detectedNpcName, bool isEng,
            IGameDialogueContext context)
        {
            if (string.IsNullOrEmpty(ocrText) || ocrText.IndexOf('\n') < 0 || string.IsNullOrEmpty(key)) return false;
            try
            {
                if (context.IsSpeakerName(detectedNpcName) || context.IsKnownSpeaker(detectedNpcName)) return false;
                string[] rows = ocrText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (rows.Length < 2) return false;
                string first = OptimizedMatcher.NormalizeInput(rows[0], isEng);
                return first.Length > 0 &&
                       string.Equals(OptimizedMatcher.NormalizeInput(key, isEng), first, StringComparison.Ordinal) &&
                       context.IsSpeakerName(key);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Speaker row check failed for \"{key}\": {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// A sentence ending, or four words or more: a line someone says, not a name or a label ("Max HP",
        /// "Talk to Illuga"). In the Genshin graph only option labels fail it (0.2% of lines).
        /// </summary>
        public static bool ReadsAsSpeech(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string t = text.Trim();
            char last = t[t.Length - 1];
            if (last is '.' or '!' or '?' or '…' or '~' or '—' or '-' or '"' or '”' or '」' or '』' or ')' or '*' or '♪')
                return true;
            int words = 0;
            bool inWord = false;
            foreach (char c in t)
            {
                bool letter = char.IsLetterOrDigit(c);
                if (letter && !inWord) words++;
                inWord = letter || (inWord && c is '\'' or '’' or '-');
            }
            return words >= 4;
        }

        private bool ConfirmMatch(string key, string npc, IGameDialogueContext context,
            Dictionary<string, string> dictionary)
        {
            if (string.IsNullOrEmpty(key) || context?.IsLoaded != true ||
                (key == _lastConfirmedKey && npc == _lastConfirmedNpc))
                return false;

            try
            {
                context.OnTextMatched(key, npc, dictionary);
                _lastConfirmedKey = key;
                _lastConfirmedNpc = npc;
                return true;
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"OnTextMatched threw for a {key.Length}-character key (chain prediction may be degraded): {ex}");
                if (Logger.IsDebugEnabled) Logger.Log.Debug($"OnTextMatched threw for key=\"{key}\" npc=\"{npc}\"");
                return false;
            }
        }
    }
}
