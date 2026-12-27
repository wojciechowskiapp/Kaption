using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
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
        /// <summary>A whole line was found, but the game is still typing this one: not shown until it stops.</summary>
        StillTyping,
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
        // The line on the screen, and the whole line that waits with the number of its read.
        private string _shownKey, _heldKey;
        private int _heldRead;
        private string _playerName = "", _packToken = "";
        private Regex _playerNameWord;

        /// <summary>
        /// The name the player typed in Settings, which the game prints, and what the pack's English lines hold in its
        /// place ("{NICKNAME}", "Rover"). Called on every tick; answers remembered for another name are forgotten.
        /// </summary>
        public void SetPlayerName(string name, string packToken)
        {
            name = name?.Trim() ?? "";
            packToken ??= "";
            if (name == _playerName && packToken == _packToken) return;
            _playerName = name;
            _packToken = packToken;
            // A whole word, and a name of two words may be split over two rows.
            _playerNameWord = name.Length == 0 || packToken.Length == 0 ? null : new Regex(
                @"(?<![\p{L}\p{N}])" + string.Join(@"\s+", name.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape)) +
                @"(?![\p{L}\p{N}])", RegexOptions.CultureInvariant);
            ClearCache();
        }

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
            _shownKey = _heldKey = null; // the panel calls this when it hides
        }

        /// <param name="heldRead">
        /// Not 0: the game may still be typing this line (<c>TypingWatch.HeldRead</c>), so a match that says the read is a
        /// whole line is not returned and does not move the conversation on. The start of a longer line is returned as ever.
        /// </param>
        public SubtitleResolution Resolve(
            string ocrText,
            string detectedNpcName,
            IGameDialogueContext contextEngine,
            OptimizedMatcher matcher,
            Dictionary<string, string> contentDict,
            int heldRead = 0)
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
                    // Anything but the same words is a guess: the start of a longer line, or the speaker's nearest one.
                    // A longer line the read does start keeps its preview when the conversation leads to it; one that is only
                    // among the speaker's lines gives way when this speaker also says just the read.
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

            // Where no remembered line answers, the matcher would weigh the player's name against the pack's token.
            if (source == ResolutionSource.None && cached == null && _playerNameWord != null && !matcher.LocalExactOnly &&
                TryExactLine(ocrText, matcher, out string namedKey, out string namedLine))
            {
                content = namedLine;
                key = namedKey;
                source = ResolutionSource.Matcher;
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

            // A name row the classifier left in the body while the line under it is still typing: the pack holds
            // the name as a key, and the matcher takes a key that fills the read's first row. Not a line.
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

        /// <summary>
        /// The pack's own line for exactly this read, closing mark included. Without a closing mark the read may still
        /// be typing, and the start of a line is often a whole shorter one ("Who's that"). When the pack has no such
        /// line and the player's name is in the read, the same line is looked up once with the pack's token there.
        /// </summary>
        private bool TryExactLine(string ocrText, OptimizedMatcher matcher, out string key, out string line)
        {
            key = line = null;
            ReadOnlySpan<char> read = ocrText.AsSpan().TrimEnd(" \r\n)\"'”’"); // "(... what's going on here...!)"
            if (read.Length == 0 || read[^1] is not ('.' or '!' or '?' or '…')) return false;
            if (IsPackLine(ocrText, matcher, out key, out line)) return true;
            string named = _playerNameWord?.Replace(ocrText, _ => _packToken);
            return named != null && !ReferenceEquals(named, ocrText) && IsPackLine(named, matcher, out key, out line);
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
                Logger.Log.Warn($"Speaker row check failed for a {key.Length}-character key: {ex.Message}");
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

        /// <summary>
        /// Whether a whole line waits. Not one that is on the screen already: without its text the panel would hide it after a
        /// second. Nor one that another of the next reads finds again: a line still being typed reads as something else by
        /// then. Not only the very next, because a read of a moving picture can miss.
        /// </summary>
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
