using System;
using OpenCvSharp;

namespace GI_Subtitles.Core.Pooling
{
    // Share native buffers across OCR ticks. Treat rented pixels as uninitialized.
    public sealed class MatPool : IDisposable
    {
        public static readonly MatPool Default = new MatPool();

        // Dispose surplus Mats to release unmanaged memory.
        public const int MaxPerKey = 4;

        private readonly IdleFrames<MatKey, Mat> _idle = new(MaxPerKey);

        public Mat Rent(int rows, int cols, MatType type)
        {
            if (rows <= 0) throw new ArgumentOutOfRangeException(nameof(rows));
            if (cols <= 0) throw new ArgumentOutOfRangeException(nameof(cols));
            var mat = _idle.Take(new MatKey(rows, cols, type));
            return mat is { IsDisposed: false } ? mat : new Mat(rows, cols, type);
        }

        // OpenCV allocates some outputs itself. Return these Mats under their resulting shape.
        public Mat RentBlank()
        {
            var mat = _idle.Take(MatKey.Blank);
            return mat is { IsDisposed: false } ? mat : new Mat();
        }

        // Null and disposed Mats are safe to return.
        public void Return(Mat mat)
        {
            if (mat == null)
            {
                return;
            }

            if (mat.IsDisposed)
            {
                return;
            }

            MatKey key;
            try
            {
                if (mat.Rows == 0 || mat.Cols == 0)
                {
                    key = MatKey.Blank;
                }
                else
                {
                    key = new MatKey(mat.Rows, mat.Cols, mat.Type());
                }
            }
            catch
            {
                mat.Dispose();
                return;
            }

            _idle.Return(key, mat);
        }

        public int Count => _idle.Count;
        public int BucketCount => _idle.BucketCount;
        internal void ReleaseIdle() => _idle.ReleaseIdle();
        public void Dispose() => _idle.Dispose();

        private readonly struct MatKey : IEquatable<MatKey>
        {
            public static readonly MatKey Blank = default;

            public readonly int Rows;
            public readonly int Cols;
            public readonly int TypeValue;

            public MatKey(int rows, int cols, MatType type)
            {
                Rows = rows;
                Cols = cols;
                TypeValue = (int)type;
            }

            public bool Equals(MatKey other) =>
                Rows == other.Rows && Cols == other.Cols && TypeValue == other.TypeValue;

            public override bool Equals(object obj) => obj is MatKey k && Equals(k);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = 17;
                    h = h * 31 + Rows;
                    h = h * 31 + Cols;
                    h = h * 31 + TypeValue;
                    return h;
                }
            }
        }
    }
}
