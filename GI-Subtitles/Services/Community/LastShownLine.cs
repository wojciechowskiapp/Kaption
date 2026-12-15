using System;

namespace GI_Subtitles.Services.Community
{
    /// <summary>The last translated line the overlay painted, for "fix this line".</summary>
    public readonly struct ShownLine
    {
        public ShownLine(string game, string lang, string enKey, string pl, string packPl, string speaker, string prevEn, DateTime at)
        {
            Game = game;
            Lang = lang;
            EnKey = enKey;
            Pl = pl;
            PackPl = packPl;
            Speaker = speaker;
            PrevEn = prevEn;
            At = at;
        }

        /// <summary>Desktop game id, also the <c>%APPDATA%\Kaption\&lt;Game&gt;</c> folder.</summary>
        public string Game { get; }
        /// <summary>Lower-case target language.</summary>
        public string Lang { get; }
        /// <summary>The dictionary key that matched.</summary>
        public string EnKey { get; }
        /// <summary>The text shown (fixes applied), before the player's name is filled in.</summary>
        public string Pl { get; }
        /// <summary>The pack's own text for <see cref="EnKey"/>.</summary>
        public string PackPl { get; }
        public string Speaker { get; }
        /// <summary>The key shown before this one, or null.</summary>
        public string PrevEn { get; }
        /// <summary>UTC time the line first appeared.</summary>
        public DateTime At { get; }

        public bool IsEmpty => EnKey == null;
    }

    /// <summary>
    /// Remembers the last shown line. Called on every subtitle tick, so recording is a lock and a few reference
    /// compares into a struct field: nothing is allocated, and a repeat of the same line keeps its time.
    /// </summary>
    public sealed class LastShownLineTracker
    {
        private readonly object _gate = new();
        private const int Capacity = 20;
        private readonly ShownLine[] _lines = new ShownLine[Capacity];
        private int _latest;
        private int _count;

        public void Record(string game, string lang, string enKey, string pl, string packPl, string speaker, DateTime atUtc)
        {
            if (string.IsNullOrEmpty(enKey) || string.IsNullOrEmpty(pl)) return;
            lock (_gate)
            {
                var cur = _lines[_latest];
                if (cur.Game != game || cur.Lang != lang)
                {
                    // A suggestion's previous-line context must stay within its translation pack.
                    Array.Clear(_lines);
                    _count = 0;
                    cur = default;
                }
                // A missing name can arrive late. Two known speakers repeating the words are separate turns.
                var previous = cur.Speaker.AsSpan().Trim();
                var name = speaker.AsSpan().Trim();
                bool sameSpeaker = name.IsEmpty || name.SequenceEqual(previous);
                bool newSpeaker = !previous.IsEmpty && !sameSpeaker;
                if (!newSpeaker && cur.EnKey != null && string.Equals(cur.EnKey, enKey, StringComparison.Ordinal))
                {
                    // Same line: take a changed text (a fix was just applied) or a name read a frame late.
                    bool sameText = string.Equals(cur.Pl, pl, StringComparison.Ordinal);
                    if (sameText && sameSpeaker) return;
                    _lines[_latest] = new ShownLine(cur.Game, cur.Lang, cur.EnKey, pl, packPl ?? cur.PackPl,
                        sameSpeaker ? cur.Speaker : speaker, cur.PrevEn, cur.At);
                    return;
                }
                _latest = (_latest + 1) % Capacity;
                _lines[_latest] = new ShownLine(game, lang, enKey, pl, packPl, name.IsEmpty ? "" : speaker, cur.EnKey, atUtc);
                if (_count < Capacity) _count++;
            }
        }

        public bool TryGet(out ShownLine line)
        {
            lock (_gate) line = _lines[_latest];
            return !line.IsEmpty;
        }

        // Freeze the order only when the player opens the window. OCR can keep running underneath it.
        internal ShownLine[] Snapshot()
        {
            lock (_gate)
            {
                var lines = new ShownLine[_count];
                int first = _latest + Capacity + 1 - _count;
                for (int i = 0; i < _count; i++)
                    lines[i] = _lines[(first + i) % Capacity];
                return lines;
            }
        }
    }
}
