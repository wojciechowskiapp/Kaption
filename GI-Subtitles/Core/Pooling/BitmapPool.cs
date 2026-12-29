using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading;

namespace GI_Subtitles.Core.Pooling
{
    /// <summary>
    /// Thread-safe pool of <see cref="Bitmap"/> instances keyed by (width, height, pixelFormat).
    /// Designed for the OCR capture loop, which allocates a new region-sized Bitmap every 100 ms.
    /// </summary>
    /// <remarks>
    /// <para>Per-key bounded capacity (<see cref="MaxPerKey"/>) — extras are disposed on return to
    /// release native pixel data when the player changes areas.</para>
    /// <para>Callers MUST NOT hold a reference to a returned Bitmap after calling
    /// <see cref="Return"/> — the pool may hand the same instance to another caller.</para>
    /// </remarks>
    public sealed class BitmapPool : IDisposable
    {
        /// <summary>Process-wide default pool. Used by the OCR capture path.</summary>
        public static readonly BitmapPool Default = new BitmapPool();

        /// <summary>Bounded per-key capacity. Extras on return are disposed.</summary>
        public const int MaxPerKey = 4;

        private readonly IdleFrames<BitmapKey, Bitmap> _idle = new(MaxPerKey);

        /// <summary>
        /// Rent a Bitmap of the requested dimensions and pixel format. Returns a ready-to-use
        /// instance — do NOT dispose; call <see cref="Return"/> when finished.
        /// </summary>
        public Bitmap Rent(int width, int height, PixelFormat pixelFormat = PixelFormat.Format32bppArgb)
        {
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            return _idle.Take(new BitmapKey(width, height, pixelFormat)) ?? new Bitmap(width, height, pixelFormat);
        }

        /// <summary>
        /// Return a previously rented Bitmap to the pool. Safe to pass <c>null</c>.
        /// Disposes the instance when the bucket is full or when the pool is disposed.
        /// </summary>
        public void Return(Bitmap bitmap)
        {
            if (bitmap == null)
            {
                return;
            }

            BitmapKey key;
            try
            {
                key = new BitmapKey(bitmap.Width, bitmap.Height, bitmap.PixelFormat);
            }
            catch
            {
                // Instance already disposed by caller — drop it silently.
                return;
            }

            _idle.Return(key, bitmap);
        }

        // A fallback or an outer catch can revisit the same rental after another reader has taken it.
        // Relinquish this capture's ownership before making the bitmap available to anyone else.
        internal void ReturnCapture(ref Bitmap rented) => Return(Interlocked.Exchange(ref rented, null));

        public int Count => _idle.Count;
        public int BucketCount => _idle.BucketCount;
        internal void ReleaseIdle() => _idle.ReleaseIdle();
        public void Dispose() => _idle.Dispose();

        /// <summary>Composite key so differently-sized captures don't share a bucket.</summary>
        private readonly struct BitmapKey : IEquatable<BitmapKey>
        {
            public readonly int Width;
            public readonly int Height;
            public readonly PixelFormat PixelFormat;

            public BitmapKey(int w, int h, PixelFormat pf)
            {
                Width = w;
                Height = h;
                PixelFormat = pf;
            }

            public bool Equals(BitmapKey other) =>
                Width == other.Width && Height == other.Height && PixelFormat == other.PixelFormat;

            public override bool Equals(object obj) => obj is BitmapKey k && Equals(k);

            public override int GetHashCode()
            {
                // Classic hand-rolled hash — no HashCode.Combine on net48 without System.HashCode.
                unchecked
                {
                    int h = 17;
                    h = h * 31 + Width;
                    h = h * 31 + Height;
                    h = h * 31 + (int)PixelFormat;
                    return h;
                }
            }
        }
    }
}
