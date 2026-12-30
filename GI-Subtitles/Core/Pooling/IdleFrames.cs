using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace GI_Subtitles.Core.Pooling;

// Limit idle frames because changing selections can leave a native buffer for every size ever seen.
internal sealed class IdleFrames<TKey, TFrame>(int perSize, long maxBytes = long.MaxValue) : IDisposable
    where TKey : struct, IEquatable<TKey>
    where TFrame : class, IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<(TKey Key, TFrame Frame, long Bytes)> _idle = new(2 * perSize);
    private long _idleBytes;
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
                _idleBytes -= _idle[i].Bytes;
                _idle.RemoveAt(i);
                return frame;
            }
            return null;
        }
    }

    public void Return(TKey key, TFrame frame, long bytes = 0)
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
                // One picture of a whole screen must not keep the smaller size in use out.
                for (int i = _idle.Count - 1; i >= 0 && matching < perSize && bytes > maxBytes - _idleBytes; i--)
                    if (_idle[i].Bytes > bytes) Drop(i);
                if (matching < perSize && bytes <= maxBytes - _idleBytes)
                {
                    if (_idle.Count == 2 * perSize) Drop(0);
                    _idle.Add((key, frame, bytes));
                    _idleBytes += bytes;
                    return;
                }
            }
        }
        frame.Dispose();
    }

    private void Drop(int index)
    {
        _idleBytes -= _idle[index].Bytes;
        _idle[index].Frame.Dispose();
        _idle.RemoveAt(index);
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
            _idleBytes = 0;
        }
    }
}
