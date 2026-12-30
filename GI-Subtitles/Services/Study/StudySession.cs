using System;
using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Translation;

namespace GI_Subtitles.Services.Study;

// The link combines these numeric flags by addition.
[Flags]
internal enum StudyMark { None = 0, NewTalk = 1, You = 2, ReplyBefore = 4 }

// Record the displayed pack line in whole UTC seconds.
internal sealed record StudyLine(string En, string Pl, string Speaker, long At, StudyMark Marks);

// Use the game's wire ID for lessons.
internal sealed record StudyLesson(string Game, IReadOnlyList<StudyLine> Lines);

// Keep dialogue in memory on the UI thread. Never write, send or log lesson lines here.
internal sealed class StudySession(Func<DateTime> utcNow = null)
{
    internal const int LessonLines = 40;
    private const int KeptLines = 500, SessionLines = 3000;
    private static readonly TimeSpan Silence = TimeSpan.FromMinutes(60);
    private const string PlayerName = "{NICKNAME}", PackPlayerName = "Traveler";

    private readonly record struct Seen(string Key, string Pl, DateTime At, DialogueContextBase Graph, long Node,
        Dictionary<string, string> Pack);

    private readonly Func<DateTime> _utcNow = utcNow ?? (() => DateTime.UtcNow);
    private readonly List<Seen> _seen = new(64);
    private readonly List<StudyLine> _lines = [];
    private StudyLesson _finished;
    private string _game, _playerRole, _lastKey, _lastLine, _lastReply, _account;
    private int _count;
    private DateTime _lastAt;
    private bool _replyBefore, _gameRan, _endedShort;

    // Defer classification to Settle to keep repeated subtitle ticks cheap.
    internal void Shown(in ComposedSubtitle line, bool partial, IGameDialogueContext context, Dictionary<string, string> pack)
    {
        if (_game == null || partial || !line.Records || line.Key == _lastKey) return;
        _lastKey = line.Key;
        // Without the game's dialogue data a menu cannot be told from a conversation.
        if (context is DialogueContextBase graph)
            _seen.Add(new Seen(line.Key, line.PackText, _utcNow(), graph, graph.ActiveNode, pack));
    }

    // Check the game every 1.5 seconds outside the subtitle path.
    internal void Watch(bool gameRunning, string account)
    {
        if (account != _account)
        {
            // Another person may be at the keyboard: what was on screen before is not theirs.
            _seen.Clear();
            End();
            _finished = null;
            _endedShort = false;
            _account = account;
        }
        Settle();
        if (_gameRan && !gameRunning) End();
        _gameRan = gameRunning;
    }

    /// <summary>Another pack is in use from the next line on. Null: its lines make no lesson.</summary>
    internal void UsePack(string game)
    {
        Settle();
        End();
        var manifest = GameRegistry.Current.Find(game);
        _game = manifest?.Desktop?.Study == null ? null : manifest.Id;
        _playerRole = manifest?.Desktop?.Study?.PlayerRole;
    }

    internal IReadOnlyCollection<StudyLine> Collected
    {
        get
        {
            Settle();
            return _lines;
        }
    }

    // Replace the last lesson only when the new session has enough lines.
    // Restarting a game must not erase a lesson.
    internal StudyLesson Lesson => Collected.Count >= LessonLines ? new StudyLesson(_game, [.. _lines]) : _finished;

    internal bool HasLesson => Collected.Count >= LessonLines || _finished != null;

    internal bool TooShort => Collected.Count == 0 ? _endedShort : _lines.Count < LessonLines;

    private void Settle()
    {
        foreach (var seen in _seen)
        {
            var (isDialogue, speaker) = seen.Graph.StudyDialogue(seen.Key);
            // A menu between two reads of a line does not make it two lines, nor does an answer already added.
            if (!isDialogue || SameInBoth(seen.Key, seen.Pl) || seen.Key == _lastLine || seen.Key == _lastReply) continue;
            DropLeadIn(seen.Key, speaker);
            if (_count > 0 && seen.At - _lastAt >= Silence) End();
            _lastAt = seen.At;
            _lastLine = seen.Key;
            _lastReply = null;
            Add(seen.Key, seen.Pl, speaker, seen.At, StudyMark.None);

            var replies = seen.Graph.StudyReplies(seen.Key, seen.Node, _playerRole, seen.Pack);
            string only = replies.Select(r => r.EnText).Distinct().Take(2).Count() == 1 ? replies[0].Translation : null;
            if (only != null)
            {
                _lastReply = replies[0].EnText;
                Add(_lastReply, only, null, seen.At, StudyMark.You);
            }
            // Which of several was picked is unknown, and so are the words when the pack has none for them.
            else _replyBefore = replies.Count > 0;
        }
        _seen.Clear();
        if (_count >= SessionLines) End();
    }

    private static bool SameInBoth(string en, string pl) => string.Equals(en, pl, StringComparison.Ordinal);

    // Replace a typewriter prefix or a speaker name when the full line arrives.
    private void DropLeadIn(string line, string speaker)
    {
        while (_lines.Count > 0 && _lines[^1] is var last
            && (last.En == speaker || last.En == _lastLine && line.StartsWith(last.En, StringComparison.Ordinal)))
        {
            _replyBefore = last.Marks.HasFlag(StudyMark.ReplyBefore);
            _lines.RemoveAt(_lines.Count - 1);
            _count--;
        }
    }

    private void Add(string en, string pl, string speaker, long at, StudyMark marks)
    {
        if (string.IsNullOrWhiteSpace(en) || string.IsNullOrWhiteSpace(pl) || SameInBoth(en, pl)) return;
        // The pack reader fills a stand-in name in on the Polish side only.
        if (en.Contains(PlayerName, StringComparison.Ordinal)) pl = pl.Replace(PackPlayerName, PlayerName, StringComparison.Ordinal);
        if (_replyBefore) marks |= StudyMark.ReplyBefore;
        _replyBefore = false;
        _lines.Add(new StudyLine(en, pl, speaker, at, marks));
        if (_lines.Count > KeptLines) _lines.RemoveAt(0);
        _count++;
    }

    private void Add(string en, string pl, string speaker, DateTime at, StudyMark marks) =>
        Add(en, pl, speaker, new DateTimeOffset(at).ToUnixTimeSeconds(), marks);

    // _lastKey stays: a line still on screen belongs to the session that is over.
    private void End()
    {
        if (_lines.Count >= LessonLines) _finished = new StudyLesson(_game, [.. _lines]);
        if (_lines.Count > 0) _endedShort = _lines.Count < LessonLines;
        _lines.Clear();
        _count = 0;
        _lastLine = _lastReply = null;
        _replyBefore = false;
    }
}
