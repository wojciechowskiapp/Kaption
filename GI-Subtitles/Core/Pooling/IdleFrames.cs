using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace GI_Subtitles.Core.Pooling;

/// <summary>
/// Keep room for the dialogue and answer regions. Ctrl+Q selections and the edges of
/// changing text can otherwise leave a native image behind for every size ever seen.
/// Only returned frames are eligible for eviction.
/// </summary>
internal sealed class IdleFrames<TKey, TFrame>(int perSize) : IDisposable
    where TKey : struct, IEquatable<TKey>
    where TFrame : class, IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<(TKey Key, TFrame Frame)> _idle = new(2 * perSize);
    private bool _disposed;

    public int Count { get { lock (_gate) return _idle.Count; } }
    public int BucketCount { get { lock (_gate) return _idle.Select(x => x.Key).Distinct().Count(); } }

    public TFrame Take(TKey key)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            for (int i = _idle.Count - 1; i >= 0; i--)
            {
                if (!_idle[i].Key.Equals(key)) continue;
                var frame = _idle[i].Frame;
                _idle.RemoveAt(i);
                return frame;
            }
            return null;
        }
    }

    public void Return(TKey key, TFrame frame)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                int matching = 0;
                foreach (var item in _idle)
                {
                    if (ReferenceEquals(item.Frame, frame)) return;
                    if (item.Key.Equals(key)) matching++;
                }
                if (matching < perSize)
                {
                    if (_idle.Count == 2 * perSize)
                    {
                        _idle[0].Frame.Dispose();
                        _idle.RemoveAt(0);
                    }
                    _idle.Add((key, frame));
                    return;
                }
            }
        }
        frame.Dispose();
    }

    // On allocation failure free the native buffers immediately, leaving checked-out images alone.
    public void ReleaseIdle() => Clear(dispose: false);
    public void Dispose() => Clear(dispose: true);

    private void Clear(bool dispose)
    {
        lock (_gate)
        {
            if (dispose) _disposed = true;
            foreach (var item in _idle) item.Frame.Dispose();
            _idle.Clear();
        }
    }
}
