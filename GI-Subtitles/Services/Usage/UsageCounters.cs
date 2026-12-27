using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Settings;
using GI_Subtitles.Services.Community;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Network;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Usage;

/// <summary>
/// The usage counts of a player who switched "Send usage counts" on (<see cref="UsageConsent"/>): fixed words from
/// <see cref="UsageItems"/> and numbers, nothing else. Off, nothing is counted, kept or sent. <see cref="Add"/> is on the
/// path of every line, so it is a flag check and one interlocked add. LicenseService takes a batch with the hourly
/// licence call; what is waiting is on disk only between runs. A batch is taken off the disk before it is sent: a crash or
/// a lost answer loses it, and it is never counted twice.
/// </summary>
public sealed class UsageCounters
{
    /// <summary>The server refuses a longer list whole.</summary>
    public const int MaxItems = 64;
    private const int KeepDays = 7;
    private const string DayFormat = "yyyy-MM-dd";

    private static readonly Lazy<UsageCounters> Shared = new(() => new UsageCounters(
        Path.Combine(GameDataPaths.Root, "usage-counts"), GameRegistry.Current.WireIds, UsageConsent.IsOn(ConfigSettingsStore.Instance),
        settingsRead: !Core.Config.Config.SettingsUnreadable));

    /// <summary>The app's own counters.</summary>
    public static UsageCounters Default => Shared.Value;

    // The write gate is always taken first, so a slow disk never holds up a caller that only counts.
    private readonly Lock _writing = new();
    private readonly Lock _gate = new();
    private readonly string _folder;
    private readonly string[] _games; // [0] is "no game"
    private readonly Func<DateTime> _now;
    private readonly long[] _cells;   // item x game, today
    private volatile bool _on;
    private volatile int _game;
    private volatile bool _firstRunOpen;

    private DateOnly _today;
    private int _epoch;
    private readonly SortedDictionary<DateOnly, Dictionary<(int Item, int Game), long>> _waiting = new();
    private readonly Dictionary<DateOnly, HashSet<(int Item, int Game)>> _told = new();
    private HashSet<string> _firstRunSteps; // null: this install's setup was not run with the counts on

    /// <param name="settingsRead">
    /// False when this start could not read Config.json: the player's answer is unknown, so nothing is counted and the
    /// waiting file stays for the next start.
    /// </param>
    public UsageCounters(string folder, IEnumerable<string> games, bool on, Func<DateTime> now = null, bool settingsRead = true)
    {
        _folder = folder;
        _games = games.Prepend(null).ToArray();
        _now = now ?? (() => DateTime.Now);
        _cells = new long[UsageItems.All.Count * _games.Length];
        _today = Today();
        if (on) Load(); else if (settingsRead) DeleteFile();
        _on = on;
    }

    private string FilePath => Path.Combine(_folder, "pending.json");
    private DateOnly Today() => DateOnly.FromDateTime(_now());

    public bool On => _on;

    /// <summary>The game later counts belong to, by its wire id; an unknown one counts as none.</summary>
    public void SetGame(string wireId) => _game = wireId == null ? 0 : Math.Max(0, Array.IndexOf(_games, wireId));

    /// <summary>Adds to a count. No lock, no allocation, no clock: safe on the read path and on any thread.</summary>
    public void Add(UsageItem item, int times = 1)
    {
        if (!_on || times <= 0) return;
        int game = item.Game == UsageGame.None ? 0 : _game;
        if (game == 0 && item.Game == UsageGame.Required) return;
        Interlocked.Add(ref _cells[item.Index * _games.Length + game], times);
    }

    /// <summary>A fact of the day (the language, the PC's memory): counted once a day, however often it is reported.</summary>
    public void AddDaily(UsageItem item)
    {
        if (!_on || item == null) return;
        lock (_gate)
        {
            if (!_on) return;
            Collect();
            var key = (item.Index, item.Game == UsageGame.None ? 0 : _game);
            if (Told(_today).Contains(key) || Waiting(_today).ContainsKey(key)) return;
            Waiting(_today)[key] = 1;
        }
    }

    /// <summary>The player agreed during this install's first setup: from now its steps count, each once ever.</summary>
    public void BeginFirstRun()
    {
        if (!_on) return;
        lock (_gate) _firstRunSteps ??= new HashSet<string>();
        _firstRunOpen = true;
        AddFirstRun(UsageItems.FirstRunEula);
    }

    /// <summary>One step of the first run. Nothing for an install that was set up before, or without the counts.</summary>
    public void AddFirstRun(UsageItem step)
    {
        if (!_firstRunOpen || !_on) return;
        lock (_gate)
        {
            if (!_on || _firstRunSteps == null || !_firstRunSteps.Add(step.Word)) return;
            if (step == UsageItems.FirstRunLine) _firstRunOpen = false;
        }
        Add(step);
    }

    /// <summary>The player's switch. Off forgets everything that was waiting, here and on disk, at once.</summary>
    public void Switch(bool on)
    {
        if (on && _on) return;
        _on = false;
        lock (_writing)
        {
            lock (_gate)
            {
                _epoch++; // a batch on its way can no longer come back
                _firstRunOpen = false;
                _firstRunSteps = null;
                _waiting.Clear();
                _told.Clear();
                Array.Clear(_cells);
                _today = Today();
            }
            DeleteFile();
            _on = on;
        }
    }

    /// <summary>
    /// The next batch, already off the disk, or null when there is nothing to send. The caller sends it on one transport
    /// attempt only and says how that went with <see cref="Settle"/>.
    /// </summary>
    public UsageBatch Take()
    {
        if (!_on) return null;
        lock (_writing)
        {
            UsageBatch batch;
            string rest;
            lock (_gate)
            {
                if (!_on) return null;
                Collect();
                batch = TakeOldest();
                if (batch == null) return null;
                rest = Serialize();
            }
            try
            {
                AtomicFile.WriteAllText(FilePath, rest);
                return batch;
            }
            catch (Exception ex) // whatever it is, the licence call goes on without the counts
            {
                // Sent and still on disk, it would be sent again by the next start.
                Logger.Log.Info($"Usage counts: not sent, the waiting file could not be written ({ex.GetType().Name}).");
                PutBack(batch);
                return null;
            }
        }
    }

    /// <summary>
    /// What became of a batch. It comes back only when the server said it stored nothing or was never reached
    /// (<paramref name="notStored"/>); after any other end it may have been stored, and it is forgotten.
    /// </summary>
    public void Settle(UsageBatch batch, bool notStored)
    {
        if (batch == null || !notStored) return;
        PutBack(batch);
    }

    /// <summary>Keeps what is waiting for the next run. Best-effort: what cannot be kept is lost.</summary>
    public void Save()
    {
        if (!_on) return;
        lock (_writing)
        {
            string all;
            lock (_gate)
            {
                if (!_on) return;
                Collect();
                all = Serialize();
            }
            try { AtomicFile.WriteAllText(FilePath, all); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Log.Info($"Usage counts: could not be kept ({ex.GetType().Name}).");
            }
        }
    }

    // ── under _gate ─────────────────────────────────────────────────────

    private Dictionary<(int, int), long> Waiting(DateOnly day) =>
        _waiting.TryGetValue(day, out var counts) ? counts : _waiting[day] = new();

    private HashSet<(int, int)> Told(DateOnly day) =>
        _told.TryGetValue(day, out var keys) ? keys : _told[day] = new();

    /// <summary>Moves the counters into their day, starts a new day when there is one and drops days the server refuses.</summary>
    private void Collect()
    {
        for (int i = 0; i < _cells.Length; i++)
        {
            if (Volatile.Read(ref _cells[i]) == 0) continue;
            long n = Interlocked.Exchange(ref _cells[i], 0);
            var key = (i / _games.Length, i % _games.Length);
            Waiting(_today)[key] = Waiting(_today).GetValueOrDefault(key) + n;
        }
        DateOnly today = Today();
        if (today == _today) return;
        _today = today;
        foreach (DateOnly day in _waiting.Keys.Concat(_told.Keys).Where(d => !Accepted(d)).Distinct().ToList())
        {
            _waiting.Remove(day);
            _told.Remove(day);
        }
    }

    private bool Accepted(DateOnly day) => day >= _today.AddDays(-KeepDays) && day <= _today.AddDays(1);

    private UsageBatch TakeOldest()
    {
        var taken = _waiting.SelectMany(d => d.Value.Select(c => (Day: d.Key, Key: c.Key, N: c.Value))).Take(MaxItems).ToList();
        if (taken.Count == 0) return null;
        var parts = new List<UsageBatch.Part>(taken.Count);
        foreach (var (day, key, n) in taken)
        {
            _waiting[day].Remove(key);
            if (_waiting[day].Count == 0) _waiting.Remove(day);
            parts.Add(new UsageBatch.Part(day, key, n, First: Told(day).Add(key)));
        }
        var events = parts.Select(p =>
        {
            UsageItem item = UsageItems.All[p.Key.Item];
            return new UsageCount(item.Event, item.Word, _games[p.Key.Game], p.N == 1 ? null : p.N, p.First ? 1 : null,
                p.Day == _today ? null : Text(p.Day));
        }).ToList();
        return new UsageBatch(new UsagePayload(Text(_today), events), parts, _epoch);
    }

    private void PutBack(UsageBatch batch)
    {
        lock (_gate)
        {
            if (!_on || batch.Epoch != _epoch) return; // switched off meanwhile
            foreach (var p in batch.Parts)
            {
                Waiting(p.Day)[p.Key] = Waiting(p.Day).GetValueOrDefault(p.Key) + p.N;
                if (p.First) Told(p.Day).Remove(p.Key);
            }
        }
    }

    private static string Text(DateOnly day) => day.ToString(DayFormat, CultureInfo.InvariantCulture);

    // ── the waiting file ────────────────────────────────────────────────

    private sealed class Stored
    {
        public Dictionary<string, StoredDay> Days { get; set; } = new();
        public List<string> FirstRun { get; set; }
    }

    private sealed class StoredDay
    {
        /// <summary>Not sent yet, by "event/word/game".</summary>
        public Dictionary<string, long> Waiting { get; set; } = new();
        /// <summary>Already reported by this install that day.</summary>
        public List<string> Told { get; set; } = new();
    }

    private string Name((int Item, int Game) key) =>
        $"{UsageItems.All[key.Item].Event}/{UsageItems.All[key.Item].Word}/{_games[key.Game]}";

    private string Serialize()
    {
        var file = new Stored { FirstRun = _firstRunSteps?.ToList() };
        foreach (DateOnly day in _waiting.Keys.Union(_told.Keys))
            file.Days[Text(day)] = new StoredDay
            {
                Waiting = _waiting.TryGetValue(day, out var counts) ? counts.ToDictionary(c => Name(c.Key), c => c.Value) : new(),
                Told = _told.TryGetValue(day, out var keys) ? keys.Select(Name).ToList() : new(),
            };
        return JsonSerializer.Serialize(file, JsonDefaults.IgnoreNulls);
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var file = JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath), JsonDefaults.Options);
            // Another version may know other words or games: what this one does not know is dropped.
            var known = new Dictionary<string, (int, int)>();
            for (int item = 0; item < UsageItems.All.Count; item++)
                for (int game = 0; game < _games.Length; game++) known[Name((item, game))] = (item, game);
            foreach (var (text, stored) in file.Days)
            {
                if (!DateOnly.TryParseExact(text, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day) || !Accepted(day)) continue;
                foreach (var (name, n) in stored.Waiting)
                    if (n > 0 && known.TryGetValue(name, out var key)) Waiting(day)[key] = n;
                foreach (string name in stored.Told)
                    if (known.TryGetValue(name, out var key)) Told(day).Add(key);
            }
            _firstRunSteps = file.FirstRun?.ToHashSet();
            _firstRunOpen = _firstRunSteps != null && !_firstRunSteps.Contains(UsageItems.FirstRunLine.Word);
        }
        catch (Exception ex)
        {
            Logger.Log.Info($"Usage counts: the waiting file is not readable, starting empty ({ex.GetType().Name}).");
            _waiting.Clear();
            _told.Clear();
        }
    }

    private void DeleteFile()
    {
        try { if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Log.Info($"Usage counts: the waiting file could not be deleted now, the next start tries again ({ex.GetType().Name}).");
        }
    }
}

/// <summary>One batch on its way: what is sent, and what comes back if the server stored nothing.</summary>
public sealed class UsageBatch
{
    internal readonly record struct Part(DateOnly Day, (int Item, int Game) Key, long N, bool First);

    internal UsageBatch(UsagePayload payload, IReadOnlyList<Part> parts, int epoch) { Payload = payload; Parts = parts; Epoch = epoch; }

    public UsagePayload Payload { get; }
    internal IReadOnlyList<Part> Parts { get; }
    internal int Epoch { get; }
}
