using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace GI_Subtitles.Services.Translation
{
    // Store sorted line numbers as deltas. Genshin's 36 million entries take 45 MB.
    // English uses four-letter runs and other languages use two characters.
    internal sealed class GramIndex
    {
        internal const int EnglishLength = 4, OtherLength = 2;
        private const int Letters = 36, ThreeLetters = Letters * Letters * Letters;

        private readonly bool _english;
        private readonly int[] _table;                 // place + 1 of every English run
        private readonly Dictionary<int, int> _places; // the same for a small pack or another language
        private readonly int[] _starts;
        private readonly byte[] _lists;                // of each run: how many lines, then their distances

        public GramIndex(LineLetters lines, int threads = 1)
        {
            _english = lines.English;
            if (lines.Total < ThreeLetters * Letters) threads = 1;
            int[] from = Stretches(lines, threads);
            int runs;
            if (_english && lines.Total >= ThreeLetters * Letters)
            {
                _table = new int[ThreeLetters * Letters];
                Parallel.For(0, threads, t => ForEachRun(lines, from[t], from[t + 1], (number, _) => _table[number] = 1));
                runs = 0;
                for (int number = 0; number < _table.Length; number++)
                    if (_table[number] != 0) _table[number] = ++runs;
            }
            else
            {
                _places = [];
                ForEachRun(lines, 0, lines.Count, (number, _) => _places.TryAdd(number, _places.Count));
                runs = _places.Count;
            }

            var parts = new Part[threads];
            Parallel.For(0, threads, t =>
            {
                var part = parts[t] = new Part(runs);
                ForEachRun(lines, from[t], from[t + 1], (number, id) => part.Count(PlaceOf(number), id));
            });

            _starts = new int[runs + 1];
            int end = 0;
            for (int place = 0; place < runs; place++)
            {
                _starts[place] = end;
                int count = 0, last = 0;
                foreach (Part part in parts) count += part.Lines[place];
                end += LineList.SizeOf(count);
                foreach (Part part in parts)
                    if (part.Lines[place] > 0) (last, end) = part.Follow(place, last, end);
            }
            _starts[runs] = end;

            _lists = new byte[end];
            for (int place = 0; place < runs; place++)
            {
                int count = 0;
                foreach (Part part in parts) count += part.Lines[place];
                LineList.Write(_lists, _starts[place], count);
            }
            Parallel.For(0, threads, t =>
                ForEachRun(lines, from[t], from[t + 1], (number, id) => parts[t].Write(_lists, PlaceOf(number), id)));
        }

        /// <summary>A missing run has offset -1.</summary>
        public int PlaceOf(ReadOnlySpan<char> run)
        {
            int number = 0;
            foreach (char c in run) number = Next(number, c);
            return PlaceOf(number);
        }

        public int CountAt(int place)
        {
            int at = _starts[place];
            return LineList.Read(_lists, ref at);
        }

        public LineList LinesAt(int place)
        {
            int at = _starts[place];
            LineList.Read(_lists, ref at);
            return new(_lists, at, _starts[place + 1]);
        }

        private int PlaceOf(int number) =>
            _table != null ? _table[number] - 1 : _places.TryGetValue(number, out int place) ? place : -1;

        private int Next(int number, char letter) => _english
            ? number % ThreeLetters * Letters + (letter <= '9' ? letter - '0' : letter - 'a' + 10)
            : number << 16 | letter;

        private void ForEachRun(LineLetters lines, int from, int to, Action<int, int> run)
        {
            int whole = (_english ? EnglishLength : OtherLength) - 1;
            for (int id = from; id < to; id++)
            {
                var letters = lines[id];
                int number = 0;
                for (int i = 0; i < letters.Length; i++)
                {
                    number = Next(number, letters[i]);
                    if (i >= whole) run(number, id);
                }
            }
        }

        // Balance threads by letter count because lines vary in length.
        private static int[] Stretches(LineLetters lines, int threads)
        {
            var from = new int[threads + 1];
            Array.Fill(from, lines.Count, 1, threads);
            long passed = 0;
            int t = 1;
            for (int id = 0; id < lines.Count && t < threads; id++)
            {
                passed += lines.LengthOf(id);
                while (t < threads && passed * threads >= lines.Total * t) from[t++] = id + 1;
            }
            return from;
        }

        // Store line numbers plus one to reserve zero for unseen lines.
        private sealed class Part(int runs)
        {
            public readonly int[] Lines = new int[runs];
            private readonly int[] _first = new int[runs], _last = new int[runs], _at = new int[runs];

            public void Count(int place, int id)
            {
                int last = _last[place];
                if (last == id + 1) return;
                if (last == 0) _first[place] = id + 1;
                else _at[place] += LineList.SizeOf(id - last);
                _last[place] = id + 1;
                Lines[place]++;
            }

            // Continue each partition from the previous thread's last line and byte offset.
            public (int Last, int End) Follow(int place, int last, int end)
            {
                int size = LineList.SizeOf(_first[place] - 1 - last) + _at[place];
                (_at[place], int own, _last[place]) = (end, _last[place], last);
                return (own, end + size);
            }

            public void Write(byte[] lists, int place, int id)
            {
                int last = _last[place];
                if (last == id + 1) return;
                _at[place] = LineList.Write(lists, _at[place], id - last);
                _last[place] = id + 1;
            }
        }
    }
}
