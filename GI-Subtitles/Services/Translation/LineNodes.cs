using System;
using System.Collections.Generic;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>Which nodes of the dialogue graph say a line. A line is known by a 64-bit hash of its normalized letters.</summary>
    internal sealed class LineNodes
    {
        private readonly ulong[] _lines;
        private readonly int[] _starts;
        private readonly long[] _nodes;

        private LineNodes(ulong[] lines, int[] starts, long[] nodes) => (_lines, _starts, _nodes) = (lines, starts, nodes);

        public int Count => _lines.Length;

        /// <summary>The nodes in the order they were added.</summary>
        public bool TryGetValue(string normalized, out ArraySegment<long> nodes)
        {
            int at = Array.BinarySearch(_lines, Hash(normalized));
            nodes = at < 0 ? [] : new ArraySegment<long>(_nodes, _starts[at], _starts[at + 1] - _starts[at]);
            return at >= 0;
        }

        private static ulong Hash(string line)
        {
            ulong hash = 14695981039346656037UL;
            foreach (char c in line) hash = (hash ^ c) * 1099511628211UL;
            return hash;
        }

        internal sealed class Builder(int capacity)
        {
            private readonly List<ulong> _lines = new(capacity);
            private readonly List<long> _nodes = new(capacity);

            public void Add(string normalized, long node)
            {
                _lines.Add(Hash(normalized));
                _nodes.Add(node);
            }

            public LineNodes Build()
            {
                ulong[] lines = [.. _lines];
                var order = new int[lines.Length];
                for (int i = 0; i < order.Length; i++) order[i] = i;
                Array.Sort(lines, order);

                var starts = new List<int>(lines.Length + 1);
                for (int i = 0; i < lines.Length; i++)
                    if (i == 0 || lines[i] != lines[i - 1]) starts.Add(i);
                var different = new ulong[starts.Count];
                for (int i = 0; i < different.Length; i++) different[i] = lines[starts[i]];
                starts.Add(lines.Length);
                for (int i = 0; i < different.Length; i++) Array.Sort(order, starts[i], starts[i + 1] - starts[i]);
                return new LineNodes(different, [.. starts], Array.ConvertAll(order, i => _nodes[i]));
            }
        }
    }
}
