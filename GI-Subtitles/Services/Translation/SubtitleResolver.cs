using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using GI_Subtitles.Core.Cache;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Translation
{
    public enum ResolutionSource
    {
        None = 0,
        MemoCache,
        HotCache,
        Matcher,
        MatcherHeaderSeparated,
        /// <summary>
        /// Map labels, menus and items can all match pack keys without being dialogue.
        /// </summary>
        NotDialogue,
        /// <summary>A whole pack line may also be the start of a longer typed line.</summary>
        StillTyping,
    }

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
    /// Resolve serially on the UI thread.
    /// The memo and prediction chain both change on confirmed matches.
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
        private string _shownKey, _heldKey;
        private int _heldRead;
        private (string Name, string Token)[] _names = [];
        private (Regex Word, string Token)[] _nameWords = [];

        /// <summary>Discard cached substitutions when the player's name changes.</summary>
        public void SetPlayerName(string name, string packToken) => SetNames([(name, packToken)]);

        public void SetNames(IEnumerable<(string Name, string Token)> names)
        {
            var set = names.Select(n => (Name: n.Name?.Trim() ?? "", n.Token)).Where(n => n.Name.Length > 0 && !string.IsNullOrEmpty(n.Token)).ToArray();
            if (set.AsSpan().SequenceEqual(_names)) return;
            _names = set;
            // A multiword name can wrap onto the next row. Match whole words only.
            _nameWords = Array.ConvertAll(set, n => (new Regex(
                @"(?<![\p{L}\p{N}])" + string.Join(@"\s+", n.Name.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape)) +
                @"(?![\p{L}\p{N}])", RegexOptions.CultureInvariant), n.Token));
            ClearCache();
        }

        /// <summary>
        /// Where required, show only graph lines or speech from a known speaker.
        /// Skip filtering until the graph loads.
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
            _shownKey = _heldKey = null; // the panel calls this when it hides
        }

        /// <summary>
        /// A held read may preview a longer line but must not
        /// confirm or advance a whole-line match.
        /// </summary>
        public SubtitleResolution Resolve(
            string ocrText,
            string detectedNpcName,
            IGameDialogueContext contextEngine,
            OptimizedMatcher matcher,
            Dictionary<string, string> contentDict,
            int heldRead = 0)
        {
            // Invalidate cached answers on reload.
            // A newly loaded graph can also disqualify an earlier match.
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
                if (Waits(cached.Key, heldRead)) return new SubtitleResolution { Source = ResolutionSource.StillTyping };
                _shownKey = cached.Key;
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
                    if (Logger.IsDebugEnabled) Logger.Log.Debug(Logger.Dialogue($"PreloadForNpc threw for \"{detectedNpcName}\""));
                }
            }

            string key = "";
            string header = "";
            string content = "";
            bool isPartialMatch = false;
            bool matcherFailed = false;
            var source = ResolutionSource.None;

            // With so few letters and no name, only the punctuation tells a reply from a label.
            string shortLine = null;
            if (matcher.isEng && ocrText?.Trim() is { Length: < 4 } reply && reply is [.., '!' or '?' or '.'] &&
                !matcher.TryGetExactValue(reply, out shortLine) && detectedNpcName.Length == 0) return default;

            // Similar-width rows can merge a name and a short reply such as Perlica and Yes.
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
                    // Keep a longer preview when the conversation leads to it.
                    // Otherwise prefer the speaker's exact short line.
                    if (hotResult != null &&
                        !string.Equals(OptimizedMatcher.NormalizeInput(hotKey, matcher.isEng), normalized, StringComparison.Ordinal) &&
                        TryExactLine(ocrText, matcher, out string exactKey, out string exactLine) &&
                        (!OptimizedMatcher.SameSurfaceText(hotKey, ocrText, orStart: true) ||
                         (!contextEngine.IsPredictedLine(hotKey) && contextEngine.SaysLine(detectedNpcName, exactKey))))
                    {
                        content = exactLine;
                        key = exactKey;
                        isPartialMatch = false;
                        source = ResolutionSource.Matcher;
                    }
                    else if (hotResult != null)
                    {
                        header = "";
                        content = hotResult;
                        key = hotKey;
                        source = ResolutionSource.HotCache;
                        if (Logger.IsDebugEnabled)
                        {
                            Logger.Log.Debug(Logger.Dialogue($"HOT CACHE {(isPartialMatch ? "PREFIX" : "HIT")} for \"{ocrText}\": \"{content}\""));
                        }
                    }
                }
                catch (Exception hotEx)
                {
                    Logger.Log.Error($"TryHotCacheMatch threw for a {ocrText?.Length ?? 0}-character read: {hotEx}");
                    if (Logger.IsDebugEnabled) Logger.Log.Debug(Logger.Dialogue($"TryHotCacheMatch threw for \"{ocrText}\""));
                    source = ResolutionSource.None;
                }
            }

            if (source == ResolutionSource.None && shortLine != null)
            {
                content = shortLine;
                key = ocrText.Trim();
                source = ResolutionSource.Matcher;
            }

            // Without substitution, the matcher would penalize the
            // player's name for differing from the pack token.
            if (source == ResolutionSource.None && cached == null && _nameWords.Length > 0 && !matcher.LocalExactOnly &&
                TryExactLine(ocrText, matcher, out string namedKey, out string namedLine))
            {
                content = namedLine;
                key = namedKey;
                source = ResolutionSource.Matcher;
            }

            // A global miss stays valid for this matcher, but new
            // conversation data can now answer from the hot cache.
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
                        if (Logger.IsDebugEnabled) Logger.Log.Debug(Logger.Dialogue($"FindClosestMatch threw for \"{ocrText}\""));
                        content = "";
                        key = "";
                        matcherFailed = true;
                    }
                    source = ResolutionSource.Matcher;
                    if (Logger.IsDebugEnabled)
                    {
                        Logger.Log.Debug(Logger.Dialogue($"Color-detected NPC=\"{detectedNpcName}\" (discarded), body match for \"{ocrText}\": content=\"{content}\""));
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
                        if (Logger.IsDebugEnabled) Logger.Log.Debug(Logger.Dialogue($"FindMatchWithHeaderSeparated threw for \"{ocrText}\""));
                        content = "";
                        key = "";
                        matcherFailed = true;
                    }
                    source = ResolutionSource.MatcherHeaderSeparated;
                }
            }

            if (key == null) key = "";

            // A name alone can be a pack key.
            // Do not display it while the dialogue below is still being typed.
            if (source != ResolutionSource.HotCache && content.Length > 0 && contextEngine?.IsLoaded == true &&
                IsSpeakerRow(ocrText, key, speaker, matcher.isEng, contextEngine))
            {
                if (Logger.IsDebugEnabled)
                    Logger.Log.Debug(Logger.Dialogue($"Speaker row, not painted: \"{ocrText}\" -> \"{key}\""));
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
                    Logger.Log.Debug(Logger.Dialogue($"Not dialogue, not painted: \"{ocrText}\" -> \"{key}\""));
                content = "";
                header = "";
                key = "";
                isPartialMatch = false;
                source = ResolutionSource.NotDialogue;
            }

            string res = string.IsNullOrEmpty(header) ? content : (header + "\n\n" + content);

            bool waits = !isPartialMatch && content.Length > 0 && Waits(key, heldRead);
            bool chainAdvanced = !isPartialMatch && !waits &&
                ConfirmMatch(key, speaker, contextEngine, contentDict);

            if (Logger.IsDebugEnabled)
            {
                Logger.Log.Debug(Logger.Dialogue($"Convert ocrResult for {ocrText}: header={header}, content={content}, key={key}"));
            }

            // Cache confirmed lines and global misses.
            // Reconsider predictions in the current conversation and retry failures.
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

            if (waits) return new SubtitleResolution { Source = ResolutionSource.StillTyping };
            if (content.Length > 0) _shownKey = key;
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

        // Require a close whole-line match or a unique typed prefix under the speaker. On 3,000 short Endfield lines
        // missing from the pack, normal matcher tolerance added 696 wrong matches and this check added 8.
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
                // The header matcher already splits longer rows.
                // Avoid searching missing lines twice.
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

        // Without closing punctuation a short line may still be growing.
        // Retry a missing name with the pack token.
        private bool TryExactLine(string ocrText, OptimizedMatcher matcher, out string key, out string line)
        {
            key = line = null;
            ReadOnlySpan<char> read = ocrText.AsSpan().TrimEnd(" \r\n)\"'”’");
            if (read.Length == 0 || read[^1] is not ('.' or '!' or '?' or '…')) return false;
            if (IsPackLine(ocrText, matcher, out key, out line)) return true;
            string named = ocrText;
            foreach (var (word, token) in _nameWords) named = word.Replace(named, _ => token);
            return !ReferenceEquals(named, ocrText) && IsPackLine(named, matcher, out key, out line);
        }

        private static bool IsPackLine(string text, OptimizedMatcher matcher, out string key, out string line) =>
            matcher.TryGetNormalizedUnique(text, out key, out line) && OptimizedMatcher.SameSurfaceText(key, text);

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
                Logger.Log.Warn($"Dialogue evidence check failed for a {key?.Length ?? 0}-character key: {ex.Message}");
                return true;
            }
        }

        // A name spoken alone or above choices is speech.
        // If the classifier already found the speaker, keep the first row.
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
                Logger.Log.Warn($"Speaker row check failed for a {key.Length}-character key: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Sentence endings or four words exclude labels.
        /// Only option labels failed in Genshin's graph (0.2% of lines).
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

        // Holding an already visible line would hide it after a second.
        // A later repeat confirms it even if the next read misses.
        private bool Waits(string key, int heldRead)
        {
            if (heldRead == 0 || key == _shownKey) return false;
            if (key == _heldKey && heldRead > _heldRead && heldRead <= _heldRead + 3) return false;
            _heldKey = key;
            _heldRead = heldRead;
            return true;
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
                if (Logger.IsDebugEnabled) Logger.Log.Debug(Logger.Dialogue($"OnTextMatched threw for key=\"{key}\" npc=\"{npc}\""));
                return false;
            }
        }
    }
}
