using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using GI_Subtitles.Services.Community;
using GI_Subtitles.Services.Data;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Assist
{
    public sealed record AssistStoredReading(string Account, string ReaderId, string Value, string Screen, DateTimeOffset SeenUtc);

    // A long gap between readings can reveal a moved interface after a game update.
    public sealed record AssistReaderHealth(string ReaderId, DateTimeOffset? LastSeenUtc, int SessionsSinceSeen);

    // Store readings locally in each game's assist.json, separated by account tag.
    // Writes are atomic and debounced.
    public sealed class AssistStore
    {
        public const string FileName = "assist.json";

        // Use this local account until a UID is known.
        public const string LocalAccount = "local";

        public static readonly TimeSpan SeenSaveEvery = TimeSpan.FromMinutes(10);

        public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        private sealed class StoredReading
        {
            public string Value { get; set; }
            public string Screen { get; set; }
            public DateTimeOffset SeenUtc { get; set; }
        }

        private sealed class StoredHealth
        {
            public DateTimeOffset? LastSeenUtc { get; set; }
            public int SessionsSinceSeen { get; set; }
        }

        private sealed class GameFile
        {
            public int Version { get; set; } = 1;
            // A random local salt makes account tags specific to this PC.
            public string Salt { get; set; }
            public Dictionary<string, Dictionary<string, StoredReading>> Accounts { get; set; } = new();
            public Dictionary<string, StoredHealth> Health { get; set; } = new();
        }

        private readonly Func<string, string> _fileFor;
        private readonly TimeSpan _debounce;
        private readonly object _lock = new object();
        private readonly Dictionary<string, GameFile> _games = new(StringComparer.Ordinal);
        private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);
        private readonly HashSet<string> _sessions = new(StringComparer.Ordinal);
        // For unreadable files, memory holds only changes since the failed read.
        private readonly HashSet<string> _unread = new(StringComparer.Ordinal);
        private Timer _timer;

        /// <summary>Raised after a game's readings changed or were deleted, from the thread that changed them.</summary>
        public event Action<string> Changed;

        // Subscribers must discard their copies after DeleteGame.
        public event Action<string> Deleted;

        public static AssistStore Default { get; } = new AssistStore(game => Path.Combine(GameDataPaths.GameDir(game), FileName), TimeSpan.FromSeconds(2));

        public AssistStore(Func<string, string> fileFor, TimeSpan debounce)
        {
            _fileFor = fileFor ?? throw new ArgumentNullException(nameof(fileFor));
            _debounce = debounce < TimeSpan.Zero ? TimeSpan.Zero : debounce;
        }

        public void Record(string gameId, string account, string readerId, string value, string screen, DateTimeOffset seenUtc)
        {
            if (string.IsNullOrEmpty(gameId) || string.IsNullOrEmpty(readerId) || value == null) return;
            account = string.IsNullOrEmpty(account) ? LocalAccount : account;
            lock (_lock)
            {
                GameFile file = Load(gameId);
                if (!file.Accounts.TryGetValue(account, out var readings)) file.Accounts[account] = readings = new();
                readings[readerId] = new StoredReading { Value = value, Screen = screen ?? "", SeenUtc = seenUtc.ToUniversalTime() };
                Seen(file, readerId, seenUtc, force: true);
                MarkDirty(gameId);
            }
            Changed?.Invoke(gameId);
        }

        // Even an unsaved reading resets the health counter.
        public void MarkSeen(string gameId, string readerId, DateTimeOffset at)
        {
            if (string.IsNullOrEmpty(gameId) || string.IsNullOrEmpty(readerId)) return;
            lock (_lock)
            {
                if (Seen(Load(gameId), readerId, at, force: false)) MarkDirty(gameId);
            }
        }

        private static bool Seen(GameFile file, string readerId, DateTimeOffset at, bool force)
        {
            if (!file.Health.TryGetValue(readerId, out StoredHealth health)) file.Health[readerId] = health = new StoredHealth();
            bool worthSaving = force || health.SessionsSinceSeen != 0 || health.LastSeenUtc == null || at - health.LastSeenUtc.Value >= SeenSaveEvery;
            if (!worthSaving) return false;
            health.LastSeenUtc = at.ToUniversalTime();
            health.SessionsSinceSeen = 0;
            return true;
        }

        // Count each enabled reader once per game and process.
        public void SessionStarted(string gameId, IEnumerable<string> readerIds)
        {
            if (string.IsNullOrEmpty(gameId) || readerIds == null) return;
            lock (_lock)
            {
                if (!_sessions.Add(gameId)) return;
                GameFile file = Load(gameId);
                bool any = false;
                foreach (string id in readerIds)
                {
                    if (string.IsNullOrEmpty(id)) continue;
                    if (!file.Health.TryGetValue(id, out StoredHealth health)) file.Health[id] = health = new StoredHealth();
                    health.SessionsSinceSeen++;
                    any = true;
                }
                if (any) MarkDirty(gameId);
            }
        }

        public IReadOnlyList<AssistStoredReading> Readings(string gameId)
        {
            if (string.IsNullOrEmpty(gameId)) return Array.Empty<AssistStoredReading>();
            lock (_lock)
            {
                return Load(gameId).Accounts
                    .SelectMany(a => a.Value.Select(r => new AssistStoredReading(a.Key, r.Key, r.Value.Value, r.Value.Screen, r.Value.SeenUtc)))
                    .OrderByDescending(r => r.SeenUtc)
                    .ToList();
            }
        }

        public IReadOnlyList<AssistReaderHealth> Health(string gameId)
        {
            if (string.IsNullOrEmpty(gameId)) return Array.Empty<AssistReaderHealth>();
            lock (_lock)
            {
                return Load(gameId).Health.OrderBy(h => h.Key, StringComparer.Ordinal)
                    .Select(h => new AssistReaderHealth(h.Key, h.Value.LastSeenUtc, h.Value.SessionsSinceSeen)).ToList();
            }
        }

        // Never store the UID or log the derived account tag.
        public string AccountTag(string gameId, string uid)
        {
            if (string.IsNullOrEmpty(gameId) || string.IsNullOrWhiteSpace(uid)) return LocalAccount;
            lock (_lock)
            {
                GameFile file = Load(gameId);
                if (string.IsNullOrEmpty(file.Salt))
                {
                    file.Salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                    MarkDirty(gameId);
                }
                return TagFor(uid, file.Salt);
            }
        }

        internal static string TagFor(string uid, string salt)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(salt + "|" + uid.Trim()));
            return "a-" + Convert.ToHexString(hash, 0, 5).ToLowerInvariant();
        }

        // Clear memory even if deletion fails.
        // Retry with an empty file so stale readings cannot return.
        public bool DeleteGame(string gameId)
        {
            if (string.IsNullOrEmpty(gameId)) return true;
            bool gone = true;
            lock (_lock)
            {
                _games[gameId] = new GameFile();
                _dirty.Remove(gameId);
                _unread.Remove(gameId);
                try
                {
                    string path = _fileFor(gameId);
                    if (File.Exists(path)) File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    gone = false;
                    Logger.Log.Warn($"In-game helper: the stored readings of {gameId} were not deleted: {ex.Message}");
                    MarkDirty(gameId);
                }
            }
            Deleted?.Invoke(gameId);
            Changed?.Invoke(gameId);
            return gone;
        }

        public void Flush()
        {
            lock (_lock)
            {
                foreach (string game in _dirty.ToArray())
                {
                    if (Write(game)) _dirty.Remove(game);
                }
                // A full disk or a held file: try again later instead of losing the reading at the next restart.
                if (_dirty.Count > 0 && _timer != null) _timer.Change(RetryAfter, Timeout.InfiniteTimeSpan);
            }
        }

        private void MarkDirty(string gameId)
        {
            if (_debounce == TimeSpan.Zero)
            {
                if (Write(gameId)) _dirty.Remove(gameId);
                else _dirty.Add(gameId); // the next change or Flush tries again
                return;
            }
            _dirty.Add(gameId);
            _timer ??= new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
            _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
        }

        private bool Write(string gameId)
        {
            try
            {
                if (_unread.Contains(gameId))
                {
                    // Merge changes made while the file was locked before writing.
                    // Never overwrite an unread file.
                    GameFile onDisk = Read(gameId, out bool stillHeld);
                    if (stillHeld) return false;
                    _unread.Remove(gameId);
                    if (onDisk != null) _games[gameId] = Merge(Clean(onDisk), _games[gameId]);
                }
                string path = _fileFor(gameId);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                AtomicFile.WriteAllText(path, JsonSerializer.Serialize(_games[gameId], Json));
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                Logger.Log.Warn($"In-game helper: the readings of {gameId} were not saved, trying again later: {ex.Message}");
                return false;
            }
        }

        // Treat missing, truncated or unsupported files as empty. A locked file still needs recovery.
        private GameFile Load(string gameId)
        {
            if (_games.TryGetValue(gameId, out GameFile loaded)) return loaded;
            GameFile file = Read(gameId, out bool held);
            if (held)
            {
                _unread.Add(gameId);
                Logger.Log.Warn($"In-game helper: the stored readings of {gameId} cannot be read right now; they are kept and read again before anything is saved.");
            }
            file = Clean(file ?? new GameFile());
            _games[gameId] = file;
            return file;
        }

        private GameFile Read(string gameId, out bool held)
        {
            held = false;
            try
            {
                string path = _fileFor(gameId);
                if (!File.Exists(path) && !AtomicFile.RecoverInterruptedSave(path)) return null;
                GameFile file = JsonSerializer.Deserialize<GameFile>(File.ReadAllText(path), Json);
                return file != null && file.Version == 1 ? file : null;
            }
            catch (Exception ex) when (ex is JsonException || ex is ArgumentException || ex is NotSupportedException)
            {
                Logger.Log.Warn($"In-game helper: the stored readings of {gameId} do not read ({ex.GetType().Name}); starting empty.");
                return null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                held = true;
                return null;
            }
        }

        private static GameFile Clean(GameFile file)
        {
            file.Accounts ??= new();
            file.Health ??= new();
            foreach (string account in file.Accounts.Where(a => a.Value == null).Select(a => a.Key).ToArray()) file.Accounts.Remove(account);
            foreach (var readings in file.Accounts.Values)
            {
                foreach (string reader in readings.Where(r => r.Value?.Value == null).Select(r => r.Key).ToArray()) readings.Remove(reader);
            }
            foreach (string reader in file.Health.Where(h => h.Value == null).Select(h => h.Key).ToArray()) file.Health.Remove(reader);
            return file;
        }

        // Keep newer readings and add session counts when merging.
        private static GameFile Merge(GameFile onDisk, GameFile since)
        {
            onDisk.Salt ??= since.Salt;
            foreach (var account in since.Accounts)
            {
                if (!onDisk.Accounts.TryGetValue(account.Key, out var readings)) onDisk.Accounts[account.Key] = readings = new();
                foreach (var reading in account.Value) readings[reading.Key] = reading.Value;
            }
            foreach (var health in since.Health)
            {
                if (!onDisk.Health.TryGetValue(health.Key, out StoredHealth known)) onDisk.Health[health.Key] = known = new StoredHealth();
                if (health.Value.LastSeenUtc != null)
                {
                    known.LastSeenUtc = health.Value.LastSeenUtc;
                    known.SessionsSinceSeen = health.Value.SessionsSinceSeen;
                }
                else
                {
                    known.SessionsSinceSeen += health.Value.SessionsSinceSeen;
                }
            }
            return onDisk;
        }
    }
}
