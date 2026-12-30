using System;
using System.Collections.Generic;
using System.Text.Json;

namespace GI_Subtitles.Services.Guess
{
    public sealed record GuessNeighbour(int Rank, string Name, string Tag, bool Hidden, int Points, int Gap);

    /// <summary>A place on a board at a moment (server time), with the player's points then.</summary>
    public sealed record GuessPlace(int Rank, int Points, DateTimeOffset At);

    public sealed record GuessBoardStanding(int Rank, int Points, int Players, GuessNeighbour Above, GuessNeighbour Below)
    {
        // With since, the server can replay the rank immediately after the player's last score.
        public GuessPlace LastScored { get; init; }

        // ahead counts strictly higher scores. Without it, a tied neighbour leaves the count unknown.
        public int? Ahead { get; init; }
    }

    // GET /api/app/guess/standing returns monthly global and game ranks. Missing boards mean no place.
    public sealed class GuessStanding
    {
        public const string GlobalBoard = "global";

        /// <summary>The board month, "2026-11" (UTC on the server).</summary>
        public string Period { get; init; }
        public DateTimeOffset? ClosesAt { get; init; }
        public GuessBoardStanding Global { get; init; }
        public IReadOnlyDictionary<string, GuessBoardStanding> Games { get; init; } = new Dictionary<string, GuessBoardStanding>();
        public int TodayPlayed { get; init; }
        public int TodayOf { get; init; }

        /// <summary>The server's clock when it answered; baselines are stamped with it, never with the PC's clock.</summary>
        public DateTimeOffset? At { get; init; }

        /// <summary>The player finished a ranked puzzle this month, with or without a place: the normal read cadence.</summary>
        public bool PlayedThisMonth { get; init; }

        // poll may supply separate intervals for active and inactive players.
        public TimeSpan? PollEvery { get; init; }
        public TimeSpan? PollIdle { get; init; }

        public GuessBoardStanding Board(string board)
        {
            if (string.IsNullOrEmpty(board)) return null;
            if (string.Equals(board, GlobalBoard, StringComparison.OrdinalIgnoreCase)) return Global;
            return Games.TryGetValue(board.ToLowerInvariant(), out var s) ? s : null;
        }

        public static GuessStanding Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                return Parse(doc.RootElement);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public static GuessStanding Parse(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object) return null;
            string period = Str(root, "period");
            if (string.IsNullOrEmpty(period)) return null;

            var games = new Dictionary<string, GuessBoardStanding>(StringComparer.Ordinal);
            bool played = root.TryGetProperty("global", out var globalEl) && Played(globalEl);
            if (root.TryGetProperty("games", out var g) && g.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in g.EnumerateObject())
                {
                    string id = p.Name.Trim().ToLowerInvariant();
                    if (id.Length == 0 || id == GlobalBoard) continue;
                    games[id] = ParseBoard(p.Value);
                    played |= Played(p.Value);
                }
            }
            // Also accept a single game object containing id and standing.
            else if (root.TryGetProperty("game", out var one) && one.ValueKind == JsonValueKind.Object
                     && Str(one, "id") is string oneId && oneId.Length > 0 && one.TryGetProperty("standing", out var st))
            {
                games[oneId.Trim().ToLowerInvariant()] = ParseBoard(st);
            }

            int todayPlayed = 0, of = 0;
            if (root.TryGetProperty("today", out var t) && t.ValueKind == JsonValueKind.Object)
            {
                todayPlayed = Int(t, "played");
                of = Int(t, "of");
            }

            TimeSpan? every = null, idle = null;
            if (root.TryGetProperty("poll", out var poll) && poll.ValueKind == JsonValueKind.Object)
            {
                every = Int(poll, "minutes") is int m and > 0 ? TimeSpan.FromMinutes(m) : null;
                idle = Int(poll, "idleMinutes") is int i and > 0 ? TimeSpan.FromMinutes(i) : null;
            }

            return new GuessStanding
            {
                Period = period,
                ClosesAt = Time(Str(root, "closesAt")),
                Global = root.TryGetProperty("global", out var gl) ? ParseBoard(gl) : null,
                Games = games,
                TodayPlayed = todayPlayed,
                TodayOf = of,
                At = Time(Str(root, "at")),
                PlayedThisMonth = played || todayPlayed > 0,
                PollEvery = every,
                PollIdle = idle,
            };
        }

        private static bool Played(JsonElement board) => board.ValueKind == JsonValueKind.Object && Int(board, "played") > 0;

        private static DateTimeOffset? Time(string s) =>
            s != null && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;

        private static GuessBoardStanding ParseBoard(JsonElement e)
        {
            if (e.ValueKind != JsonValueKind.Object) return null;
            int rank = Int(e, "rank");
            if (rank < 1) return null; // "no place yet" (rank null) is no standing for the notice
            return new GuessBoardStanding(rank, Int(e, "points"), Int(e, "players"),
                e.TryGetProperty("above", out var a) ? ParseNeighbour(a) : null,
                e.TryGetProperty("below", out var b) ? ParseNeighbour(b) : null)
            {
                LastScored = e.TryGetProperty("lastScored", out var ls) ? ParsePlace(ls) : null,
                Ahead = ParseAhead(e, rank),
            };
        }

        // The count of higher scores must be a whole number within the places above the player.
        private static int? ParseAhead(JsonElement e, int rank) =>
            e.TryGetProperty("ahead", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) && n >= 0 && n < rank
                ? n : null;

        private static GuessPlace ParsePlace(JsonElement e)
        {
            if (e.ValueKind != JsonValueKind.Object) return null;
            int rank = Int(e, "rank"), points = Int(e, "points");
            return rank >= 1 && points >= 1 && Time(Str(e, "at")) is DateTimeOffset at ? new GuessPlace(rank, points, at) : null;
        }

        private static GuessNeighbour ParseNeighbour(JsonElement e)
        {
            if (e.ValueKind != JsonValueKind.Object) return null;
            bool hidden = e.TryGetProperty("hidden", out var h) && h.ValueKind == JsonValueKind.True;
            return new GuessNeighbour(Int(e, "rank"), hidden ? null : Str(e, "name"), hidden ? null : Str(e, "tag"),
                hidden, Int(e, "points"), Int(e, "gap"));
        }

        private static string Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static int Int(JsonElement e, string name)
        {
            if (!e.TryGetProperty(name, out var v)) return 0;
            if (v.ValueKind == JsonValueKind.Number)
            {
                if (v.TryGetInt32(out int i)) return i;
                if (v.TryGetDouble(out double d) && !double.IsNaN(d)) return (int)Math.Clamp(Math.Round(d), int.MinValue, int.MaxValue);
            }
            return 0;
        }
    }
}
