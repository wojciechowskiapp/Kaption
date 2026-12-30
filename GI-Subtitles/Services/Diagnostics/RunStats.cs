using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Translation;

namespace GI_Subtitles.Services.Diagnostics
{
    public enum HeldBy { SubtitlesOnDialogue, GameNotInFront, DialogueFrameShown, GameWindow, MemoryShort }

    public enum ReadStart { Still, Early, Forced, ByPlayer, Unprepared }

    // Keep counters across subtitle sessions for the whole run.
    // The capture tick takes this lock ten times a second.
    public sealed class RunStats
    {
        // Keep recent untranslated lines in memory only for feedback the player sends.
        public const int KeptMisses = 10;

        public static RunStats Default { get; } = new();

        private readonly object _gate = new();
        private readonly Histogram _reads = new(), _delays = new();
        private readonly Queue<string> _misses = new();
        private readonly int[] _outcomes = new int[Enum.GetValues<ReadOutcome>().Length], _starts = new int[Enum.GetValues<ReadStart>().Length];
        private readonly long[] _heldMs = new long[Enum.GetValues<HeldBy>().Length];
        private readonly Dictionary<string, int> _closedGates = new();
        private int _timeouts, _found, _clipped, _blackFrames, _noPicture, _waitedForReader;
        private int _missing, _missingUnnamed;
        private string _pendingMiss, _lastMatched, _lastClipped;
        private bool _pendingUnnamed;
        private long _lastTickMs = -1, _inFrontMs;
        private int _quickUses, _quickEmpty, _quickFailed, _quickLastLines, _quickLastSegments, _quickLastMatched;

        public void Read(double ms)
        {
            lock (_gate) _reads.Add(ms);
        }

        public void ReadTimedOut(double limitMs)
        {
            lock (_gate)
            {
                _reads.Add(limitMs);
                _timeouts++;
            }
        }

        // Wait for a distinct line before counting a miss. Ignore partial typing and misreads after a match.
        // Count unnamed speech separately because item descriptions can look like narration.
        public void Outcome(ReadOutcome outcome, string text, bool unnamedMiss = false, bool gameInFront = true)
        {
            lock (_gate)
            {
                _outcomes[(int)outcome]++;
                // Outside the game the text could be private chat or email. Keep only the count.
                if (!gameInFront) return;
                bool miss = outcome == ReadOutcome.Unmatched || unnamedMiss;
                if (!miss && outcome != ReadOutcome.Matched) return;
                if (miss && SameLine(_lastMatched, text)) return;
                if (_pendingMiss != null && !SameLine(_pendingMiss, text)) SettleMissLocked();
                (_pendingMiss, _pendingUnnamed) = (miss ? text : null, unnamedMiss);
                if (!miss) _lastMatched = text;
            }
        }

        private void SettleMissLocked()
        {
            if (_pendingUnnamed) _missingUnnamed++;
            else _missing++;
            _misses.Enqueue(_pendingMiss);
            while (_misses.Count > KeptMisses) _misses.Dequeue();
            _pendingMiss = null;
        }

        // The shorter read must match the longer one's prefix within one error per twelve letters.
        // Two different endings still mean separate lines.
        internal static bool SameLine(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            int n = Math.Min(a.Length, b.Length), wrong = n / 12;
            ReadOnlySpan<char> start = a.AsSpan(0, n), other = b.AsSpan(0, n);
            return start.Equals(other, StringComparison.OrdinalIgnoreCase)
                || (wrong > 0 && OptimizedMatcher.CalculateLevenshteinDistance(start, other, wrong) <= wrong);
        }

        public void LineShown(double? lateMs)
        {
            lock (_gate)
            {
                _found++;
                // Over a minute it was not this line that changed (a scene without dialogue, the PC asleep).
                if (lateMs is >= 0 and < 60_000) _delays.Add(lateMs.Value);
            }
        }

        public void ReadStarted(ReadStart why)
        {
            lock (_gate) _starts[(int)why]++;
        }

        public void WaitedForReader()
        {
            lock (_gate) _waitedForReader++;
        }

        public void GateClosed(string gate)
        {
            lock (_gate) _closedGates[gate] = _closedGates.GetValueOrDefault(gate) + 1;
        }

        /// <summary>The subtitle did not fit its panel and lost its end. Laid out many times, counted once.</summary>
        public void LineClipped(string text)
        {
            lock (_gate)
            {
                if (string.IsNullOrEmpty(text) || string.Equals(text, _lastClipped, StringComparison.Ordinal)) return;
                _lastClipped = text;
                _clipped++;
            }
        }

        // Frame times use Environment.TickCount64 in milliseconds.
        public void GameFrame(bool black, long nowMs)
        {
            lock (_gate)
            {
                _inFrontMs += SinceLastTickLocked(nowMs);
                if (black) _blackFrames++;
            }
        }

        public void NoPicture(long nowMs)
        {
            lock (_gate)
            {
                _inFrontMs += SinceLastTickLocked(nowMs);
                _noPicture++;
            }
        }

        public void Held(HeldBy why, long nowMs)
        {
            lock (_gate) _heldMs[(int)why] += SinceLastTickLocked(nowMs);
        }

        // The time since the last tick belongs to what this one found; a longer gap means subtitles were off.
        private long SinceLastTickLocked(long nowMs)
        {
            long since = _lastTickMs < 0 ? 0 : nowMs - _lastTickMs;
            _lastTickMs = nowMs;
            return since is > 0 and <= SessionEvidence.MaxFrameGapMs ? since : 0;
        }

        public void QuickTranslated(int lines, int segments, int matched)
        {
            lock (_gate)
            {
                _quickUses++;
                if (lines == 0) _quickEmpty++;
                (_quickLastLines, _quickLastSegments, _quickLastMatched) = (lines, segments, matched);
            }
        }

        public void QuickTranslateFailed()
        {
            lock (_gate) { _quickUses++; _quickFailed++; }
        }

        public JsonObject Reading()
        {
            lock (_gate)
            {
                var o = new JsonObject
                {
                    ["reads"] = _reads.Count,
                    ["timeouts"] = _timeouts,
                    ["lines_found"] = _found,
                    ["lines_missing"] = _missing + (_pendingMiss != null && !_pendingUnnamed ? 1 : 0),
                    ["lines_missing_unnamed"] = _missingUnnamed + (_pendingMiss != null && _pendingUnnamed ? 1 : 0),
                    ["lines_clipped"] = _clipped,
                    ["in_front_s"] = _inFrontMs / 1000,
                    ["black_frames"] = _blackFrames,
                    ["no_picture"] = _noPicture,
                    ["waited_for_reader"] = _waitedForReader,
                    ["outcomes"] = CountsLocked<ReadOutcome>(i => _outcomes[i]),
                    ["started"] = CountsLocked<ReadStart>(i => _starts[i]),
                    ["held_s"] = CountsLocked<HeldBy>(i => _heldMs[i] / 1000),
                };
                if (_closedGates.Count > 0)
                {
                    var gates = new JsonObject();
                    foreach (var (gate, times) in _closedGates) gates[gate] = times;
                    o["start_stopped_by"] = gates;
                }
                if (_reads.Count > 0)
                {
                    o["median_ms"] = _reads.At(0.5);
                    o["p90_ms"] = _reads.At(0.9);
                    o["longest_ms"] = _reads.Longest;
                }
                if (_delays.Count > 0)
                {
                    o["delay_median_ms"] = _delays.At(0.5);
                    o["delay_p90_ms"] = _delays.At(0.9);
                }
                return o;
            }
        }

        private static JsonObject CountsLocked<T>(Func<int, long> of) where T : struct, Enum
        {
            var o = new JsonObject();
            foreach (T value in Enum.GetValues<T>())
                if (of(Convert.ToInt32(value)) is > 0 and var n) o[value.ToString()] = n;
            return o;
        }

        public JsonObject QuickTranslate()
        {
            lock (_gate)
            {
                if (_quickUses == 0) return null;
                return new JsonObject
                {
                    ["uses"] = _quickUses, ["empty"] = _quickEmpty, ["failed"] = _quickFailed,
                    ["last_lines"] = _quickLastLines, ["last_segments"] = _quickLastSegments, ["last_matched"] = _quickLastMatched,
                };
            }
        }

        /// <summary>The newest lines without a translation. Game text: only for a note the player sends.</summary>
        public string[] Misses()
        {
            lock (_gate)
            {
                var all = new List<string>(_misses);
                if (_pendingMiss != null) all.Add(_pendingMiss);
                return all.TakeLast(KeptMisses).ToArray();
            }
        }

        // Ten-percent buckets keep the median within 5% using fixed storage.
        internal sealed class Histogram
        {
            private const double Step = 1.1;
            private readonly int[] _buckets = new int[128]; // 1.1^127 ms is about three minutes

            public int Count { get; private set; }
            public int Longest { get; private set; }

            public void Add(double ms)
            {
                if (double.IsNaN(ms)) return;
                ms = Math.Clamp(ms, 1, 180_000);
                _buckets[Math.Min(_buckets.Length - 1, (int)(Math.Log(ms) / Math.Log(Step)))]++;
                Count++;
                Longest = Math.Max(Longest, (int)Math.Round(ms));
            }

            public int At(double share)
            {
                if (Count == 0) return 0;
                int rank = Math.Max(1, (int)Math.Ceiling(share * Count)), seen = 0;
                for (int i = 0; i < _buckets.Length; i++)
                    if ((seen += _buckets[i]) >= rank) return Math.Min(Longest, (int)Math.Round(Math.Pow(Step, i + 0.5)));
                return Longest;
            }
        }
    }
}
