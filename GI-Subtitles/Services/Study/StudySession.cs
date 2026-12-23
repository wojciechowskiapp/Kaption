using System;
using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Translation;

namespace GI_Subtitles.Services.Study;

/// <summary>What is known about a line besides its words. The numbers are the link's (they add up).</summary>
[Flags]
internal enum StudyMark { None = 0, NewTalk = 1, You = 2, ReplyBefore = 4 }

/// <summary>One line the player saw, as the pack has it. <see cref="At"/>: when it showed, whole seconds UTC.</summary>
internal sealed record StudyLine(string En, string Pl, string Speaker, long At, StudyMark Marks);

/// <summary>The lines one lesson is made of. <see cref="Game"/> is the wire id.</summary>
internal sealed record StudyLesson(string Game, IReadOnlyList<StudyLine> Lines);

/// <summary>
/// The conversations of the last game, for "Lesson from your last game". They live in memory only: nothing here
/// writes a file, sends a request or logs a line. UI thread only.
/// </summary>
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
    private readonly Queue<StudyLine> _lines = new();
    private StudyLesson _finished;
    private string _game, _playerRole, _lastKey, _lastLine, _lastReply, _account;
    private int _count;
    private DateTime _lastAt;
    private bool _replyBefore, _gameRan;

    /// <summary>
    /// The subtitle path's one call, on every tick a subtitle shows. The same line again is one comparison; a new one
    /// is one append. What the line is gets decided later, in <see cref="Settle"/>.
    /// </summary>
    internal void Shown(in ComposedSubtitle line, bool partial, IGameDialogueContext context, Dictionary<string, string> pack)
    {
        if (_game == null || partial || !line.Records || line.Key == _lastKey) return;
        _lastKey = line.Key;
        // Without the game's dialogue data a menu cannot be told from a conversation.
        if (context is DialogueContextBase graph)
            _seen.Add(new Seen(line.Key, line.PackText, _utcNow(), graph, graph.ActiveNode, pack));
    }

    /// <summary>The app's 1.5 s look at the game, away from the subtitle path.</summary>
    internal void Watch(bool gameRunning, string account)
    {
        if (account != _account)
        {
            // Another person may be at the keyboard: what was on screen before is not theirs.
            _seen.Clear();
            End();
            _finished = null;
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

    /// <summary>The lines of the session that is running now.</summary>
    internal IReadOnlyCollection<StudyLine> Collected
    {
        get
        {
            Settle();
            return _lines;
        }
    }

    /// <summary>
    /// The last game with enough lines, or null. A new session takes over once it has enough of its own, so a game
    /// that was only restarted does not take the lesson away.
    /// </summary>
    internal StudyLesson Lesson => Collected.Count >= LessonLines ? new StudyLesson(_game, [.. _lines]) : _finished;

    private void Settle()
    {
        foreach (var seen in _seen)
        {
            var (isDialogue, speaker) = seen.Graph.StudyDialogue(seen.Key);
            // A menu between two reads of a line does not make it two lines, nor does an answer already added.
            if (!isDialogue || seen.Key == _lastLine || seen.Key == _lastReply) continue;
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

    private void Add(string en, string pl, string speaker, long at, StudyMark marks)
    {
        if (string.IsNullOrWhiteSpace(en) || string.IsNullOrWhiteSpace(pl)) return;
        // The pack reader fills a stand-in name in on the Polish side only.
        if (en.Contains(PlayerName, StringComparison.Ordinal)) pl = pl.Replace(PackPlayerName, PlayerName, StringComparison.Ordinal);
        if (_replyBefore) marks |= StudyMark.ReplyBefore;
        _replyBefore = false;
        _lines.Enqueue(new StudyLine(en, pl, speaker, at, marks));
        if (_lines.Count > KeptLines) _lines.Dequeue();
        _count++;
    }

    private void Add(string en, string pl, string speaker, DateTime at, StudyMark marks) =>
        Add(en, pl, speaker, new DateTimeOffset(at).ToUnixTimeSeconds(), marks);

    // _lastKey stays: a line still on screen belongs to the session that is over.
    private void End()
    {
        if (_lines.Count >= LessonLines) _finished = new StudyLesson(_game, [.. _lines]);
        _lines.Clear();
        _count = 0;
        _lastLine = _lastReply = null;
        _replyBefore = false;
    }
}
