using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;

namespace GI_Subtitles.Services.Translation
{
    internal sealed class LineLetters
    {
        private readonly byte[] _english; // a-z and 0-9 need one byte each
        private readonly char[] _other;
        private readonly int[] _starts;

        [ThreadStatic] private static char[] t_letters;

        public LineLetters(IReadOnlyList<string> lines, bool english, int threads = 1)
        {
            English = english;
            var some = new ParallelOptions { MaxDegreeOfParallelism = threads };
            _starts = new int[lines.Count + 1];
            Parallel.For(0, lines.Count, some, id => _starts[id + 1] = OptimizedMatcher.Normalize(lines[id], english, Buffer(lines[id].Length)));
            for (int id = 0; id < lines.Count; id++)
            {
                Longest = Math.Max(Longest, _starts[id + 1]);
                _starts[id + 1] += _starts[id];
            }
            if (english) _english = new byte[_starts[^1]];
            else _other = new char[_starts[^1]];
            Parallel.For(0, lines.Count, some, id =>
            {
                char[] letters = Buffer(lines[id].Length);
                var normalized = letters.AsSpan(0, OptimizedMatcher.Normalize(lines[id], english, letters));
                if (english) Encoding.Latin1.GetBytes(normalized, _english.AsSpan(_starts[id]));
                else normalized.CopyTo(_other.AsSpan(_starts[id]));
            });
        }

        public bool English { get; }
        public int Count => _starts.Length - 1;
        public int Longest { get; }
        public long Total => _starts[^1];
        public int LengthOf(int id) => _starts[id + 1] - _starts[id];

        /// <summary>The line's letters, good until this thread asks for another line.</summary>
        public ReadOnlySpan<char> this[int id]
        {
            get
            {
                int length = LengthOf(id);
                if (!English) return _other.AsSpan(_starts[id], length);
                char[] letters = Buffer(Longest);
                Encoding.Latin1.GetChars(_english.AsSpan(_starts[id], length), letters);
                return letters.AsSpan(0, length);
            }
        }

        public bool Is(int id, ReadOnlySpan<char> text) => LengthOf(id) == text.Length && StartsWith(id, text);

        public bool StartsWith(int id, ReadOnlySpan<char> text)
        {
            if (LengthOf(id) < text.Length) return false;
            return English
                ? Ascii.Equals(_english.AsSpan(_starts[id], text.Length), text)
                : _other.AsSpan(_starts[id], text.Length).SequenceEqual(text);
        }

        public bool Same(int a, int b) => LengthOf(a) == LengthOf(b) && StartsWith(a, b);

        public bool StartsWith(int line, int start) => English
            ? _english.AsSpan(_starts[line], LengthOf(line)).StartsWith(_english.AsSpan(_starts[start], LengthOf(start)))
            : _other.AsSpan(_starts[line], LengthOf(line)).StartsWith(_other.AsSpan(_starts[start], LengthOf(start)));

        private static char[] Buffer(int length) =>
            t_letters is { } letters && letters.Length >= length ? letters : t_letters = new char[Math.Max(length, 1024)];
    }
}
