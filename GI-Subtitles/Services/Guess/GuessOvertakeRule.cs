using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GI_Subtitles.Services.Guess
{
    // Use server time for each baseline. Older saved ranks may lack a timestamp.
    public sealed record GuessBaseline(string Period, int Rank, int Points, DateTimeOffset? At = null);

    // Each board stores period, rank, points and optional server time (at) in the same Config object.
    public sealed class GuessBaselines
    {
        public static readonly GuessBaselines Empty = new(new Dictionary<string, GuessBaseline>());

        private readonly IReadOnlyDictionary<string, GuessBaseline> _boards;

        public GuessBaselines(IReadOnlyDictionary<string, GuessBaseline> boards) =>
            _boards = boards ?? new Dictionary<string, GuessBaseline>();

        public GuessBaseline this[string board] =>
            board != null && _boards.TryGetValue(board.ToLowerInvariant(), out var b) ? b : null;

        public GuessBaselines With(string board, GuessBaseline value)
        {
            var copy = _boards.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            if (value == null) copy.Remove(board.ToLowerInvariant());
            else copy[board.ToLowerInvariant()] = value;
            return new GuessBaselines(copy);
        }

        public string ToJson()
        {
            var o = new JsonObject();
            foreach (var (board, b) in _boards.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var e = new JsonObject { ["period"] = b.Period, ["rank"] = b.Rank, ["points"] = b.Points };
                if (b.At is DateTimeOffset at) e["at"] = GuessOvertakeRule.Iso(at);
                o[board] = e;
            }
            return o.ToJsonString();
        }

        // Invalid JSON or missing period and rank reset the baselines without blocking startup.
        public static GuessBaselines Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return Empty;
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return Empty;
                var boards = new Dictionary<string, GuessBaseline>(StringComparer.Ordinal);
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    var e = p.Value;
                    if (e.ValueKind != JsonValueKind.Object) continue;
                    string period = e.TryGetProperty("period", out var pe) && pe.ValueKind == JsonValueKind.String ? pe.GetString() : null;
                    int rank = e.TryGetProperty("rank", out var r) && r.TryGetInt32(out int ri) ? ri : 0;
                    int points = e.TryGetProperty("points", out var pt) && pt.TryGetInt32(out int pi) ? pi : 0;
                    DateTimeOffset? at = e.TryGetProperty("at", out var a) && a.ValueKind == JsonValueKind.String
                                         && DateTimeOffset.TryParse(a.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                        ? parsed : null;
                    if (string.IsNullOrEmpty(period) || rank < 1) continue;
                    boards[p.Name.ToLowerInvariant()] = new GuessBaseline(period, rank, points, at);
                }
                return new GuessBaselines(boards);
            }
            catch (JsonException)
            {
                return Empty;
            }
        }
    }

    public sealed record GuessOvertake(string Board, int From, int To, GuessNeighbour Above)
    {
        public bool IsGlobal => string.Equals(Board, GuessStanding.GlobalBoard, StringComparison.Ordinal);
    }

    public enum GuessCheckResult
    {
        NoPlace,
        First,
        NoPoints,
        /// <summary>Lower than the reference, and more players have more points now than were above then: a pass.</summary>
        Passed,
        // A tie-break alone proves no pass.
        // Keep the reference until a drop on points can be established.
        TieBreak,
        /// <summary>Fewer points than the reference had (a result of the player's own was voided): re-based, no notice.</summary>
        OwnPointsFell,
        NothingNew,
        // A disagreement with the last score means the standing may be stale. Skip this board.
        StaleCopy,
    }

    public sealed record GuessBoardCheck(string Board, GuessBoardStanding Current, GuessBaseline Reference, bool FromLastScore, GuessCheckResult Result);

    // Compare against the newer of the stored rank and the rank just after scoring, even if the app was closed.
    // Keep the higher rank while a notice waits so the player sees the full drop.
    public static class GuessOvertakeRule
    {
        public sealed record Outcome(GuessOvertake Candidate, GuessBaselines Baselines)
        {
            public IReadOnlyList<GuessBoardCheck> Checks { get; init; } = Array.Empty<GuessBoardCheck>();
        }

        public static IReadOnlyList<string> Watched(string gameBoard) =>
            string.IsNullOrWhiteSpace(gameBoard) || string.Equals(gameBoard, GuessStanding.GlobalBoard, StringComparison.OrdinalIgnoreCase)
                ? new[] { GuessStanding.GlobalBoard }
                : new[] { gameBoard.Trim().ToLowerInvariant(), GuessStanding.GlobalBoard };

        // Use the local delivery day for untimed ranks so a replay cannot report the same pass twice.
        public static Outcome Evaluate(GuessBaselines baselines, GuessStanding standing, string gameBoard, string lastShownDay = null,
                                       Func<DateTimeOffset, string> localDay = null)
        {
            baselines ??= GuessBaselines.Empty;
            if (standing == null) return new Outcome(null, baselines);
            localDay ??= t => GuessNotifySettings.Today(t.LocalDateTime);
            GuessOvertake candidate = null;
            var checks = new List<GuessBoardCheck>();
            foreach (string board in Watched(gameBoard))
            {
                GuessBoardStanding current = standing.Board(board);
                if (current == null)
                {
                    checks.Add(new GuessBoardCheck(board, null, baselines[board], false, GuessCheckResult.NoPlace));
                    continue; // no place this month: keep what we had
                }
                GuessBaseline stored = baselines[board];
                if (stored != null && !string.Equals(stored.Period, standing.Period, StringComparison.Ordinal)) stored = null;
                GuessBaseline reference = stored;
                bool fromLastScore = false;
                if (IsStaleCopy(current))
                {
                    // Stamping stale data advances since past the score
                    // and prevents the server from replaying it.
                    checks.Add(new GuessBoardCheck(board, current, stored, false, GuessCheckResult.StaleCopy));
                    continue;
                }
                if (UsesLastScore(current, stored, standing.Period, lastShownDay, localDay) is GuessPlace last)
                {
                    // Save the newer scoring rank to avoid requesting the same replay again.
                    reference = new GuessBaseline(standing.Period, last.Rank, last.Points, last.At);
                    baselines = baselines.With(board, reference);
                    fromLastScore = true;
                }
                var now = new GuessBaseline(standing.Period, current.Rank, current.Points, standing.At);
                GuessCheckResult result;
                if (reference == null) result = GuessCheckResult.First;
                else if (current.Points <= 0) result = GuessCheckResult.NoPoints;
                else if (current.Points < reference.Points) result = GuessCheckResult.OwnPointsFell;
                else if (current.Rank > reference.Rank) result = PassedOnPoints(current, reference.Rank) ? GuessCheckResult.Passed : GuessCheckResult.TieBreak;
                else result = GuessCheckResult.NothingNew;
                checks.Add(new GuessBoardCheck(board, current, reference, fromLastScore, result));
                if (result == GuessCheckResult.Passed)
                {
                    // The game board comes first in Watched, so it wins when both dropped.
                    candidate ??= new GuessOvertake(board, reference.Rank, current.Rank, current.Above);
                    continue;
                }
                // Rebasing on a tie can hide a later pass on points.
                if (result == GuessCheckResult.TieBreak)
                {
                    // Timestamp untimed ranks after one replay to avoid sending since=0 repeatedly.
                    if (reference.At == null && standing.At is DateTimeOffset readAt)
                        baselines = baselines.With(board, reference with { At = readAt });
                    continue;
                }
                baselines = baselines.With(board, now); // first read, new month, no points yet, own points fell, same or better
            }
            return new Outcome(candidate, baselines) { Checks = checks };
        }

        private static GuessPlace UsesLastScore(GuessBoardStanding current, GuessBaseline stored, string period, string lastShownDay,
                                                Func<DateTimeOffset, string> localDay)
        {
            if (current.LastScored is not GuessPlace last) return null;
            if (stored == null) return last;
            if (stored.At is DateTimeOffset seen) return last.At > seen ? last : null;
            // More points prove a later score even without a stored timestamp.
            if (last.Points > stored.Points) return last;
            // Same points: with a notice delivered this month it is likely the delivered place. It stays, unless the
            // last score came on a later day than that notice.
            return ToldThisMonth(lastShownDay, period, localDay) && string.CompareOrdinal(localDay(last.At), lastShownDay) <= 0 ? null : last;
        }

        // Comparing snapshots with different scores could turn a climb into an apparent loss.
        public static bool IsStaleCopy(GuessBoardStanding current) =>
            current?.LastScored is GuessPlace last && last.Points != current.Points;

        // Convert the start of the UTC month to a local day.
        // A month prefix can duplicate notices near midnight.
        private static bool ToldThisMonth(string lastShownDay, string period, Func<DateTimeOffset, string> localDay)
        {
            if (string.IsNullOrEmpty(lastShownDay) || string.IsNullOrEmpty(period)) return false;
            if (!DateTimeOffset.TryParseExact(period + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                              DateTimeStyles.AssumeUniversal, out var start))
                return lastShownDay.StartsWith(period + "-", StringComparison.Ordinal);
            return string.CompareOrdinal(lastShownDay, localDay(start)) >= 0;
        }

        // Without the server count, a strictly stronger neighbour proves everyone
        // above has more points. A tie proves nothing.
        public static int? AheadOnPoints(GuessBoardStanding current)
        {
            if (current == null) return null;
            if (current.Ahead is int ahead) return ahead;
            return current.Above != null && current.Above.Points > current.Points ? current.Rank - 1 : null;
        }

        // Only referenceRank minus one players were ahead before.
        // At least referenceRank must now lead on points.
        public static bool PassedOnPoints(GuessBoardStanding current, int referenceRank) =>
            AheadOnPoints(current) is int ahead && ahead >= referenceRank;

        // Reset the notified board too, even if the player switched games while the notice waited.
        public static GuessBaselines Delivered(GuessBaselines baselines, GuessStanding standing, string gameBoard, string noticeBoard = null)
        {
            baselines ??= GuessBaselines.Empty;
            if (standing == null) return baselines;
            var boards = Watched(gameBoard).ToList();
            if (!string.IsNullOrWhiteSpace(noticeBoard) && !boards.Contains(noticeBoard.Trim().ToLowerInvariant()))
                boards.Add(noticeBoard.Trim().ToLowerInvariant());
            foreach (string board in boards)
                if (standing.Board(board) is GuessBoardStanding s && !IsStaleCopy(s)) // a stale copy keeps its stored place, as in Evaluate
                    baselines = baselines.With(board, new GuessBaseline(standing.Period, s.Rank, s.Points, standing.At));
            return baselines;
        }

        // Send since per board as game:time,global:time.
        // Use zero for missing timestamps to request lastScored.
        public static string Since(GuessBaselines baselines, string gameBoard) =>
            string.Join(",", Watched(gameBoard).Select(b => b + ":" + (baselines?[b]?.At is DateTimeOffset at ? Iso(at) : "0")));

        /// <summary>The server's time format: UTC, milliseconds, "Z".</summary>
        public static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        // Explain missed notices in the local log without naming other players.
        public static string Describe(GuessStanding standing, Outcome outcome, TimeSpan nextRead)
        {
            var sb = new StringBuilder("Guess standing");
            if (standing == null) return sb.Append(": no standing in the answer; next read in ").Append(nextRead).Append('.').ToString();
            sb.Append(" (").Append(standing.Period).Append("): ");
            var checks = outcome?.Checks ?? Array.Empty<GuessBoardCheck>();
            if (checks.All(c => c.Result == GuessCheckResult.NoPlace))
                sb.Append(standing.PlayedThisMonth ? "no place this month yet (played)" : "nothing played this month");
            else
                sb.Append(string.Join("; ", checks.Select(DescribeCheck)));
            sb.Append(outcome?.Candidate is GuessOvertake c ? $"; notice: {c.Board}" : "; no notice");
            return sb.Append("; next read in ").Append(nextRead).Append('.').ToString();
        }

        private static string DescribeCheck(GuessBoardCheck c)
        {
            if (c.Current == null) return $"{c.Board} no place";
            string head = $"{c.Board} #{c.Current.Rank} ({c.Current.Points} pts)";
            string from = c.Reference == null ? null
                : c.FromLastScore ? $"#{c.Reference.Rank} after the last score ({Short(c.Reference.At)})"
                : $"#{c.Reference.Rank} at the last read";
            return c.Result switch
            {
                GuessCheckResult.First => head + " first place seen, kept as the start",
                GuessCheckResult.NoPoints => head + " no points yet",
                GuessCheckResult.Passed => $"{head} passed: {from} → #{c.Current.Rank}",
                GuessCheckResult.TieBreak => AheadOnPoints(c.Current) is int ahead
                    ? $"{head} lower than {from} on tie-breaks only ({ahead} with more points), the reference kept"
                    : $"{head} lower than {from} behind a player with the same points; who has more is not known, the reference kept",
                GuessCheckResult.OwnPointsFell => $"{head} own points fell since {from} ({c.Reference.Points} → {c.Current.Points}, a void), re-based",
                GuessCheckResult.StaleCopy => $"{head} a stale copy (the last score has {c.Current.LastScored?.Points} pts), skipped, the stored place kept",
                _ => $"{head} nothing new (was {from})",
            };
        }

        private static string Short(DateTimeOffset? t) =>
            t is DateTimeOffset v ? v.UtcDateTime.ToString("yyyy-MM-dd HH:mm'Z'", CultureInfo.InvariantCulture) : "unknown time";
    }
}
