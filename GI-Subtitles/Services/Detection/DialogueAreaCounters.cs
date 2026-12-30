using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using GI_Subtitles.Services.Community;
using GI_Subtitles.Services.Data;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Detection
{
    public sealed record FirstRunReport(
        string Area, string Mode, string Shape, bool MeasuredShape, bool PickerOpened, int Placements, int MatchedLines,
        string FirstLine, bool SessionCheckRaised);

    /// <summary>
    /// Local per-game area.json stores counts and buckets only. No text, coordinates or titles leave the PC.
    /// Writes are thread-safe, debounced and atomic.
    /// </summary>
    public sealed class DialogueAreaCounters
    {
        public const string FileName = "area.json";

        /// <summary>The first translation after setup counts as the first run.</summary>
        public const string FirstRunPendingKey = "Area.FirstRunPending";

        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        private sealed class GameFile
        {
            public int Version { get; set; } = 1;
            public Dictionary<string, int> Areas { get; set; } = new();
            public Dictionary<string, int> Shapes { get; set; } = new();
            public Dictionary<string, int> Drawings { get; set; } = new();
            public Dictionary<string, int> PlacedAgain { get; set; } = new();
            public FirstRunReport FirstRun { get; set; }
        }

        private readonly Func<string, string> _fileFor;
        private readonly TimeSpan _debounce;
        private readonly object _lock = new();
        private readonly Dictionary<string, GameFile> _games = new(StringComparer.Ordinal);
        private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);
        private Timer _timer;

        public static DialogueAreaCounters Default { get; } =
            new(game => Path.Combine(GameDataPaths.GameDir(game), FileName), TimeSpan.FromSeconds(5));

        public DialogueAreaCounters(Func<string, string> fileFor, TimeSpan debounce)
        {
            _fileFor = fileFor ?? throw new ArgumentNullException(nameof(fileFor));
            _debounce = debounce < TimeSpan.Zero ? TimeSpan.Zero : debounce;
        }

        public static string ShapeOf(int width, int height)
        {
            if (width <= 0 || height <= 0) return "other";
            double a = (double)width / height;
            if (Math.Abs(a - 16.0 / 9.0) < 0.02) return "16:9";
            if (Math.Abs(a - 16.0 / 10.0) < 0.02) return "16:10";
            if (a > 2.3 && a < 2.42) return "21:9";
            if (Math.Abs(a - 4.0 / 3.0) < 0.02) return "4:3";
            return "other";
        }

        /// <summary>The centred band matches WuWa and Endfield at 21:9.</summary>
        public static bool IsMeasuredShape(int width, int height) => height > 0 && (double)width / height >= 16.0 / 9.0 - 0.01;

        public static string NameOf(AreaOrigin origin) => origin switch
        {
            AreaOrigin.Followed => "followed",
            AreaOrigin.Widened => "widened",
            AreaOrigin.Drawn => "drawn",
            AreaOrigin.Typed => "typed",
            AreaOrigin.Chosen => "chosen",
            AreaOrigin.Undone => "undone",
            _ => "placed",
        };

        public void CountChoice(string gameId, string choice) => Change(gameId, f => Add(f.Areas, choice));

        public const string KeptWidened = "keptWidened";
        public const string KeptMine = "keptMine";

        /// <summary>A client width of zero means the game window was unknown.</summary>
        public void CountArea(string gameId, AreaOrigin origin, int clientWidth, int clientHeight) => Change(gameId, f =>
        {
            Add(f.Areas, NameOf(origin));
            if (clientWidth > 0 && origin is AreaOrigin.Placed or AreaOrigin.Followed) Add(f.Shapes, ShapeOf(clientWidth, clientHeight));
        });

        public void CountDrawing(string gameId, AreaVerdict verdict)
        {
            string key = verdict switch
            {
                AreaVerdict.Fits => "fits",
                AreaVerdict.CutsText => "cutsText",
                AreaVerdict.TooBig => "tooBig",
                AreaVerdict.Elsewhere => "elsewhere",
                AreaVerdict.OutsideGame => "outsideGame",
                _ => null,
            };
            if (key != null) Change(gameId, f => Add(f.Drawings, key));
        }

        public void CountPlacedAgain(string gameId, string reason) => Change(gameId, f => Add(f.PlacedAgain, reason));

        /// <summary>Record the first run only once per game.</summary>
        public bool RecordFirstRun(string gameId, FirstRunReport report)
        {
            bool written = false;
            Change(gameId, f =>
            {
                if (f.FirstRun != null) return;
                f.FirstRun = report;
                written = true;
            });
            return written;
        }

        public string Describe(string gameId)
        {
            if (string.IsNullOrEmpty(gameId)) return "";
            lock (_lock)
            {
                GameFile f = Load(gameId);
                static string Part(Dictionary<string, int> d) => string.Join(" ", d.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"));
                return $"Area: {Part(f.Areas)}; shapes {Part(f.Shapes)}; again {Part(f.PlacedAgain)}; drawings {Part(f.Drawings)}.";
            }
        }

        public int Get(string gameId, string bucket, string key)
        {
            lock (_lock)
            {
                GameFile f = Load(gameId);
                Dictionary<string, int> d = bucket switch
                {
                    "areas" => f.Areas,
                    "shapes" => f.Shapes,
                    "drawings" => f.Drawings,
                    _ => f.PlacedAgain,
                };
                return d.TryGetValue(key, out int n) ? n : 0;
            }
        }

        public FirstRunReport FirstRun(string gameId)
        {
            lock (_lock) return Load(gameId).FirstRun;
        }

        public void Flush()
        {
            lock (_lock)
            {
                foreach (string game in _dirty.ToArray())
                    if (Write(game)) _dirty.Remove(game);
            }
        }

        private static void Add(Dictionary<string, int> d, string key) => d[key] = d.TryGetValue(key, out int n) ? n + 1 : 1;

        private void Change(string gameId, Action<GameFile> change)
        {
            if (string.IsNullOrEmpty(gameId)) return;
            lock (_lock)
            {
                change(Load(gameId));
                _dirty.Add(gameId);
                if (_debounce == TimeSpan.Zero)
                {
                    if (Write(gameId)) _dirty.Remove(gameId);
                    return;
                }
                _timer ??= new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
                _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
            }
        }

        private bool Write(string gameId)
        {
            try
            {
                AtomicFile.WriteAllText(_fileFor(gameId), JsonSerializer.Serialize(_games[gameId], Json));
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                Logger.Log.Warn($"Dialogue area counters of {gameId} were not saved: {ex.Message}");
                return false;
            }
        }

        // These counts are expendable. Start over if the file is unavailable or unreadable.
        private GameFile Load(string gameId)
        {
            if (_games.TryGetValue(gameId, out GameFile loaded)) return loaded;
            GameFile file = null;
            try
            {
                string path = _fileFor(gameId);
                if (File.Exists(path) || AtomicFile.RecoverInterruptedSave(path))
                    file = JsonSerializer.Deserialize<GameFile>(File.ReadAllText(path), Json);
            }
            catch (Exception ex) when (ex is JsonException || ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException || ex is ArgumentException)
            {
                Logger.Log.Warn($"Dialogue area counters of {gameId} do not read ({ex.GetType().Name}); starting again.");
            }
            if (file == null || file.Version != 1) file = new GameFile();
            file.Areas ??= new();
            file.Shapes ??= new();
            file.Drawings ??= new();
            file.PlacedAgain ??= new();
            _games[gameId] = file;
            return file;
        }
    }
}
