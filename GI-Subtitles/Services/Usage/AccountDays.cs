using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Community;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Network;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Usage;

/// <summary>
/// "Play statistics on my account": the numbers of each day and game that go to the player's account with the hourly
/// licence call (contracts/api/license-heartbeat-request.schema.json, `days`). Kept apart from the local history
/// (<see cref="SubtitleUsage"/>), so nothing counted before this version, or while the account keeps no statistics, is
/// ever sent. Numbers and the ids of the game's own characters only. Counted on the UI thread, sent from the timer's.
/// </summary>
/// <param name="allowed">The player was told and has it on. Asked at every count and every send.</param>
internal sealed class AccountDays(string folder, Func<bool> allowed)
{
    /// <summary>The server's limits: rows in one call, how old a day may be, and a day's bounds.</summary>
    internal const int MaxRows = 40, MaxAgeDays = 44, MaxCharacters = 30;
    private const int MaxSeconds = 86_400, MaxLines = 50_000, MaxQuick = 10_000;
    /// <summary>The local hour that comes twice when the clocks go back.</summary>
    private const int MaxHourMinutes = 120;
    private const long SaveEveryMs = 60_000;

    internal static AccountDays Default { get; } = new(Path.Combine(GameDataPaths.Root, "usage", "v2"),
        // A start that could not read the settings does not know the answer: no.
        () => !Config.SettingsUnreadable && PlayStatsNotice.Default.Allowed);

    /// <summary>Whether play counts for the account now: the player's word on this PC, and the account's own switch.</summary>
    internal bool Allows(string account)
    {
        if (!allowed()) return false;
        lock (_lock) return Open(account) && _state.On != false;
    }

    /// <summary>One day and game on this PC. <see cref="Sent"/>: the server has these totals.</summary>
    internal sealed class Row
    {
        public DateOnly Day { get; set; }
        public string Game { get; set; }
        public int Lines { get; set; }
        public int Quick { get; set; }
        public int[] HourSeconds { get; set; } = new int[24];
        public Dictionary<string, int> Characters { get; set; } = new();
        public bool Sent { get; set; }
    }

    /// <summary>The file: the account's own switch as the server last said it (null: it said nothing), and the days.</summary>
    internal sealed class State
    {
        public bool? On { get; set; }
        /// <summary>
        /// The activation the days are sent under. It stays the same for a PC until the player removes the device. The server
        /// adds up two of them, so a new one starts from nothing.
        /// </summary>
        public string Device { get; set; }
        public List<Row> Days { get; set; } = new();
    }

    internal sealed record Batch(string Account, IReadOnlyList<PlayDay> Days, IReadOnlyList<Row> Rows, IReadOnlyList<int> Changes);

    private readonly object _lock = new();
    private readonly Dictionary<Row, int> _changes = new();
    private State _state;
    private string _account, _file;
    private bool _unsaved;
    private long _nextSaveAt;

    internal void Played(string account, string game, DateOnly day, int hour, int seconds) =>
        Change(account, game, day, row => row.HourSeconds[hour] += seconds);

    /// <param name="character">The speaker's id in the game's character data, null when the app does not know them.</param>
    internal void Line(string account, string game, DateOnly day, string character) => Change(account, game, day, row =>
    {
        row.Lines++;
        if (character != null) row.Characters[character] = row.Characters.GetValueOrDefault(character) + 1;
    });

    internal void QuickTranslation(string account, string game, DateOnly day) => Change(account, game, day, row => row.Quick++);

    private void Change(string account, string game, DateOnly day, Action<Row> change)
    {
        if (string.IsNullOrEmpty(game) || !allowed()) return;
        lock (_lock)
        {
            // Nothing is counted for an account whose player switched the statistics off on the site.
            if (!Open(account) || _state.On == false) return;
            var row = _state.Days.Find(r => r.Day == day && r.Game == game);
            if (row == null) _state.Days.Add(row = new Row { Day = day, Game = game });
            change(row);
            row.Sent = false;
            _changes[row] = _changes.GetValueOrDefault(row) + 1;
            _unsaved = true;
        }
    }

    /// <summary>
    /// The days the server does not have yet, newest first. Null when it did not last say it wants them. Each is a total and
    /// the server keeps the larger one, so a day may go as often as it takes to hear that it is stored.
    /// </summary>
    internal Batch Take(string account, string device, DateOnly today)
    {
        if (!allowed()) return null;
        lock (_lock)
        {
            if (!Open(account)) return null;
            if (_state.Device != device)
            {
                if (_state.Device != null) { _state.Days.Clear(); _changes.Clear(); }
                _state.Device = device;
                _unsaved = true;
            }
            var oldest = today.AddDays(-MaxAgeDays);
            _unsaved |= _state.Days.RemoveAll(r => r.Day < oldest || r.Sent && r.Day < today.AddDays(-1)) > 0;
            Save();
            // The activation is on disk before anything goes under it.
            if (_state.On != true || _unsaved) return null;
            var rows = _state.Days.Where(r => !r.Sent).OrderByDescending(r => r.Day).ThenBy(r => r.Game, StringComparer.Ordinal).Take(MaxRows).ToList();
            return rows.Count == 0 ? null : new Batch(account, rows.ConvertAll(Payload), rows, rows.ConvertAll(r => _changes.GetValueOrDefault(r)));
        }
    }

    /// <summary>The server answered. <paramref name="on"/> is the account's switch, null from an older server.</summary>
    internal void Answered(string account, Batch batch, bool? on, bool stored)
    {
        lock (_lock)
        {
            if (!Open(account)) return;
            if (on == false)
            {
                // The site deleted what the account had. Later play starts from nothing, when it is on again.
                if (_state.On == false && _state.Days.Count == 0) return;
                _state.Days.Clear();
                _changes.Clear();
            }
            else if (stored && batch?.Account == account)
            {
                for (int i = 0; i < batch.Rows.Count; i++)
                    if (_changes.GetValueOrDefault(batch.Rows[i]) == batch.Changes[i]) batch.Rows[i].Sent = true;
            }
            // No answer to the question never starts the counting of an account that said no.
            _state.On = on ?? (_state.On == false ? false : null);
            _unsaved = true;
            Save();
        }
    }

    /// <summary>At most one write a minute, or now when the app closes.</summary>
    internal void SaveSoon(long millis, bool now = false)
    {
        lock (_lock)
        {
            if (!_unsaved || !now && millis < _nextSaveAt) return;
            _nextSaveAt = millis + SaveEveryMs;
            Save();
        }
    }

    private static PlayDay Payload(Row row)
    {
        int seconds = Math.Min(row.HourSeconds.Sum(), MaxSeconds), lines = Math.Min(row.Lines, MaxLines);
        var minutes = row.HourSeconds.Select(s => Math.Min(s / 60, MaxHourMinutes)).ToArray();
        var characters = row.Characters.OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal)
            .Take(MaxCharacters).ToDictionary(c => c.Key, c => Math.Min(c.Value, lines));
        return new PlayDay(row.Day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), row.Game, seconds, lines,
            row.Quick > 0 ? Math.Min(row.Quick, MaxQuick) : null, minutes.Any(m => m > 0) ? minutes : null, characters.Count > 0 ? characters : null);
    }

    private bool Open(string account)
    {
        if (_account == account) return _state != null;
        Save();
        (_account, _state, _file) = (account, null, null);
        _changes.Clear();
        _unsaved = false;
        if (string.IsNullOrEmpty(account)) return false;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes("kaption-usage-v2/" + account));
        string file = Path.Combine(folder, Convert.ToHexString(digest) + ".json");
        try
        {
            _state = File.Exists(file) ? JsonSerializer.Deserialize<State>(File.ReadAllText(file)) : new State();
            _state.Days = _state.Days.Where(r => r is { Game: not null, HourSeconds.Length: 24, Characters: not null }).ToList();
        }
        catch (Exception error) when (error is JsonException or ArgumentNullException or NullReferenceException)
        {
            Logger.Log.Warn($"Play statistics: the waiting days could not be read, starting again ({error.GetType().Name}).");
            _state = new State();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Never write over a file that could not be read. The next account change or start tries again.
            Logger.Log.Warn($"Play statistics: not counted until the next start ({error.GetType().Name}).");
            return false;
        }
        _file = file;
        return true;
    }

    private void Save()
    {
        if (!_unsaved || _file == null) return;
        try
        {
            AtomicFile.WriteAllText(_file, JsonSerializer.Serialize(_state));
            _unsaved = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Logger.Log.Warn($"Play statistics: save deferred ({error.GetType().Name}).");
        }
    }
}
