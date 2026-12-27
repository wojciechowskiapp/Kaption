using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GI_Subtitles.Services.Community;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Usage;

// Local only. One aggregate per calendar day and game, never captured text or session timestamps.
internal sealed record SubtitleDay(DateOnly Day, string Game, int Seconds, int Lines = 0);
internal sealed record SubtitleYear(int Year, int Days, long Seconds, IReadOnlyDictionary<string, long> ByGame, long Lines);

internal sealed class SubtitleUsage(string folder)
{
    private readonly Dictionary<(DateOnly Day, string Game), (int Seconds, int Lines)> _days = new();
    private string _account, _file;
    private (string Game, long Millis, DateTime At)? _last;
    private int _unsaved;
    private bool _changed;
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
                // A new account has no samples yet.
            }
            catch (JsonException)
            {
                // Keep the original for recovery. A failed move, like a failed read, must stop
                // this sample before we bind the account to a file we might overwrite.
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
        _last = (activeGame, millis, localNow);
        if (previous is not { } last || last.Game != activeGame) return;
        long elapsed = millis - last.Millis;
        // A suspended PC or a blocked UI thread cannot attest that the game stayed in front.
        if (elapsed < 1000 || elapsed > 20000) return;
        int seconds = (int)(elapsed / 1000);
        _last = (activeGame, millis - elapsed % 1000, localNow);
        var dayKey = DateOnly.FromDateTime(localNow);
        int today = Math.Min(seconds, (int)localNow.TimeOfDay.TotalSeconds);
        if (today < seconds) Add(DateOnly.FromDateTime(last.At), activeGame, seconds - today);
        Add(dayKey, activeGame, today);
        _unsaved += seconds;
        if (_unsaved >= 60) TrySave(millis);
    }

    // Only defer writes. Once an account is loaded, samples still belong to its in-memory totals.
    // Switching accounts and exiting call Flush directly so pending rows cannot be silently discarded.
    private void TrySave(long millis)
    {
        if (millis < _retryWriteAt) return;
        try { Flush(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _retryWriteAt = millis + 60_000;
            Logger.Log.Warn($"Local usage save deferred ({error.GetType().Name}).");
        }
    }

    /// <summary>A new translated line on screen. In memory only: the next save by <see cref="Tick"/> writes it.</summary>
    internal void Line(string account, string game, DateTime localNow)
    {
        if (_file != null && _account == account && !string.IsNullOrEmpty(game)) Add(DateOnly.FromDateTime(localNow), game, 0, lines: 1);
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
        if (_file == null || !_changed) return;
        var rows = _days.Select(p => new SubtitleDay(p.Key.Day, p.Key.Game, p.Value.Seconds, p.Value.Lines));
        AtomicFile.WriteAllText(_file, JsonSerializer.Serialize(rows));
        _unsaved = 0;
        _changed = false;
        _retryWriteAt = 0;
    }
}
