using System;
using System.Collections.Generic;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>Ascending line numbers in a byte array, each as its distance from the one before: one byte up to 127.</summary>
    internal ref struct LineList
    {
        private readonly byte[] _bytes;
        private readonly int _end;
        private int _at;

        public LineList(byte[] bytes, int from, int end) => (_bytes, _at, _end) = (bytes, from, end);

        public readonly LineList GetEnumerator() => this;
        public int Current { get; private set; } = -1;

        public bool MoveNext()
        {
            if (_at == _end) return false;
            Current += Read(_bytes, ref _at) + 1;
            return true;
        }

        public readonly int[] ToArray()
        {
            var lines = new List<int>();
            foreach (int id in this) lines.Add(id);
            return [.. lines];
        }

        public static byte[] Of(IEnumerable<int> ascending)
        {
            var bytes = new List<byte>();
            Span<byte> one = stackalloc byte[5];
            int last = -1;
            foreach (int id in ascending)
            {
                bytes.AddRange(one[..Write(one, 0, id - last - 1)]);
                last = id;
            }
            return [.. bytes];
        }

        public static int SizeOf(int value) => value < 1 << 7 ? 1 : value < 1 << 14 ? 2 : value < 1 << 21 ? 3 : value < 1 << 28 ? 4 : 5;

        public static int Write(Span<byte> to, int at, int value)
        {
            for (; value > 127; value >>= 7) to[at++] = (byte)(value | 128);
            to[at++] = (byte)value;
            return at;
        }

        public static int Read(byte[] from, ref int at)
        {
            int value = from[at++];
            if (value < 128) return value;
            value &= 127;
            for (int shift = 7; ; shift += 7)
            {
                int part = from[at++];
                value |= (part & 127) << shift;
                if (part < 128) return value;
            }
        }
    }
}
