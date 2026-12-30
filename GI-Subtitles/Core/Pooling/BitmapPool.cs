using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading;

namespace GI_Subtitles.Core.Pooling
{
    // Share bitmaps across capture threads to avoid allocating native pixels every 100 ms.
    public sealed class BitmapPool : IDisposable
    {
        public static readonly BitmapPool Default = new BitmapPool();

        public const int MaxPerKey = 4;

        private readonly IdleFrames<BitmapKey, Bitmap> _idle = new(MaxPerKey, 32 * 1024 * 1024);

        // Return rented bitmaps instead of disposing them. Another thread can reuse them immediately.
        public Bitmap Rent(int width, int height, PixelFormat pixelFormat = PixelFormat.Format32bppArgb)
        {
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            return _idle.Take(new BitmapKey(width, height, pixelFormat)) ?? new Bitmap(width, height, pixelFormat);
        }

        // Dispose surplus bitmaps to release native memory after region changes.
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
                return;
            }

            long stride = ((long)key.Width * Image.GetPixelFormatSize(key.PixelFormat) + 31) / 32 * 4;
            _idle.Return(key, bitmap, stride * key.Height);
        }

        // Clear ownership before returning the bitmap.
        // A later catch could otherwise return another reader's rental.
        internal void ReturnCapture(ref Bitmap rented) => Return(Interlocked.Exchange(ref rented, null));

        public int Count => _idle.Count;
        public int BucketCount => _idle.BucketCount;
        internal void ReleaseIdle() => _idle.ReleaseIdle();
        public void Dispose() => _idle.Dispose();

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
