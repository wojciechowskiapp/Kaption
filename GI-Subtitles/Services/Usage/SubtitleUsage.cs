using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using GI_Subtitles.Services.Community;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Usage;

// Local only. One aggregate per calendar day and game, never captured text or session timestamps.
internal sealed record SubtitleDay(DateOnly Day, string Game, int Seconds, int Lines = 0);
internal sealed record SubtitleYear(int Year, int Days, long Seconds, IReadOnlyDictionary<string, long> ByGame, long Lines);

/// <param name="sent">The days that go to the player's account, counted beside this history. Null keeps them out.</param>
internal sealed class SubtitleUsage(string folder, AccountDays sent = null)
{
    private readonly Dictionary<(DateOnly Day, string Game), (int Seconds, int Lines)> _days = new();
    private string _account, _file;
    private (string Game, long Millis, DateTime At, bool Sent)? _last;
    private int _unsaved;
    private bool _changed;
    private readonly System.Threading.Lock _gate = new();
    private SubtitleDay[] _pending;
    private Task<Exception> _writer;
    private long _retryWriteAt;

    internal void Tick(string account, string activeGame, DateTime localNow, long millis)
    {
        if (_account != account)
        {
            Flush();
            _last = null;
            _days.Clear();
            _file = null;
            _account = null;
            if (string.IsNullOrEmpty(account)) return;
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes("kaption-usage-v1/" + account));
            string file = Path.Combine(folder, Convert.ToHexString(digest) + ".json");
            try
            {
                var history = JsonSerializer.Deserialize<SubtitleDay[]>(File.ReadAllText(file));
                foreach (var day in history ?? [])
                    if (day?.Game != null && (day.Seconds > 0 || day.Lines > 0)) _days[(day.Day, day.Game)] = (day.Seconds, day.Lines);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
            }
            catch (JsonException)
            {
                // Stop if the original cannot be read or moved.
                // Never bind an account to a file we might overwrite.
                File.Move(file, file + "." + Guid.NewGuid().ToString("N") + ".corrupt");
            }
            _account = account;
            _file = file;
        }
        if (_file == null || string.IsNullOrEmpty(activeGame))
        {
            _last = null;
            TrySave(millis);
            return;
        }
        var previous = _last;
        bool allowed = sent?.Allows(account) == true;
        _last = (activeGame, millis, localNow, allowed);
        if (previous is not { } last || last.Game != activeGame) return;
        long elapsed = millis - last.Millis;
        // A suspended PC or a blocked UI thread cannot attest that the game stayed in front.
        if (elapsed < 1000 || elapsed > 20000) return;
        int seconds = (int)(elapsed / 1000);
        _last = (activeGame, millis - elapsed % 1000, localNow, allowed);
        var dayKey = DateOnly.FromDateTime(localNow);
        int thisHour = Math.Min(seconds, localNow.Minute * 60 + localNow.Second);
        Played(DateOnly.FromDateTime(last.At), last.At.Hour, seconds - thisHour);
        Played(dayKey, localNow.Hour, thisHour);
        _unsaved += seconds;
        if (_unsaved >= 60) TrySave(millis);

        void Played(DateOnly day, int hour, int time)
        {
            if (time <= 0) return;
            Add(day, activeGame, time);
            // An interval that began before the player was told is not the account's.
            if (last.Sent) sent.Played(account, activeGame, day, hour, time);
        }
    }

    private void TrySave(long millis)
    {
        lock (_gate)
        {
            if (millis < _retryWriteAt) return;
            QueueSave();
        }
    }

    private void QueueSave()
    {
        if (_changed)
        {
            _pending = _days.Select(p => new SubtitleDay(p.Key.Day, p.Key.Game, p.Value.Seconds, p.Value.Lines)).ToArray();
            _unsaved = 0;
            _changed = false;
        }
        if (_pending != null && _writer is not { IsCompleted: false }) _writer = Task.Run(WritePending);
    }

    private Exception WritePending()
    {
        while (true)
        {
            SubtitleDay[] rows;
            lock (_gate) rows = _pending;
            try
            {
                AtomicFile.WriteAllText(_file, JsonSerializer.Serialize(rows));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                lock (_gate) _retryWriteAt = Environment.TickCount64 + 60_000;
                Logger.Log.Warn($"Local usage save deferred ({error.GetType().Name}).");
                return error;
            }
            lock (_gate)
            {
                _retryWriteAt = 0;
                if (rows != _pending) continue;
                _pending = null;
                _writer = null;
                return null;
            }
        }
    }

    /// <summary>A new translated line on screen. In memory only: the next save by <see cref="Tick"/> writes it.</summary>
    /// <param name="character">The speaker's id in the game's character data, null when the app does not know them.</param>
    internal void Line(string account, string game, DateTime localNow, string character = null)
    {
        if (_file == null || _account != account || string.IsNullOrEmpty(game)) return;
        var day = DateOnly.FromDateTime(localNow);
        Add(day, game, 0, lines: 1);
        sent?.Line(account, game, day, character);
    }

    private void Add(DateOnly day, string game, int seconds, int lines = 0)
    {
        if (seconds <= 0 && lines <= 0) return;
        var sum = _days.GetValueOrDefault((day, game));
        _days[(day, game)] = (sum.Seconds + seconds, sum.Lines + lines);
        _changed = true;
    }

    internal SubtitleYear Year(string account, int year)
    {
        var days = _days.Where(p => _account == account && p.Key.Day.Year == year).ToArray();
        return new(year, days.Where(p => p.Value.Seconds > 0).Select(p => p.Key.Day).Distinct().Count(), days.Sum(p => (long)p.Value.Seconds),
            days.GroupBy(p => p.Key.Game).ToDictionary(g => g.Key, g => g.Sum(p => (long)p.Value.Seconds)), days.Sum(p => (long)p.Value.Lines));
    }

    internal void BreakInterval() => _last = null;

    internal void Flush()
    {
        // Finish the old account before clearing its totals. Retry a failed periodic save here.
        Task<Exception> writing;
        lock (_gate) writing = _writer;
        writing?.GetAwaiter().GetResult();
        lock (_gate)
        {
            QueueSave();
            writing = _writer;
        }
        if (writing?.GetAwaiter().GetResult() is { } error) throw error;
    }
}
