using System;
using System.Drawing;
using System.Drawing.Imaging;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Pooling;

namespace GI_Subtitles.Services.Capture
{
    /// <summary>
    /// A window Windows hides from recordings (WDA_EXCLUDEFROMCAPTURE) is missing from this copy too. Windows 10 refuses that
    /// for the subtitles, so there a frame includes them.
    /// </summary>
    public sealed class GdiScreenCapture : IScreenCapture
    {
        // CopyFromScreen fails every tick on the secure desktop.
        // Share the log throttle across short-lived readers.
        private static readonly ThrottledLogger CaptureErrorLog =
            new ThrottledLogger(TimeSpan.FromSeconds(60));

        public bool IsAvailable => true;

        public bool HoldsFrame => false;

        public Bitmap CaptureRegion(int x, int y, int width, int height)
        {
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

            Bitmap bitmap = null;
            try
            {
                bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                return CaptureRegionInto(x, y, width, height, bitmap);
            }
            catch
            {
                bitmap?.Dispose();
                throw;
            }
        }

        public Bitmap CaptureRegionInto(int x, int y, int width, int height, Bitmap destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

            if (destination.Width < width || destination.Height < height)
                throw new ArgumentException(
                    $"Destination Bitmap too small: got {destination.Width}x{destination.Height}, need >= {width}x{height}",
                    nameof(destination));

            // Keep the byte layout compatible with the bitmap pool.
            if (destination.PixelFormat != PixelFormat.Format32bppArgb
                && destination.PixelFormat != PixelFormat.Format32bppRgb
                && destination.PixelFormat != PixelFormat.Format32bppPArgb)
            {
                throw new ArgumentException(
                    $"Destination Bitmap pixel format {destination.PixelFormat} is not supported by GDI capture; use Format32bppArgb.",
                    nameof(destination));
            }

            try
            {
                using (Graphics g = Graphics.FromImage(destination))
                {
                    g.CopyFromScreen(x, y, 0, 0, new Size(width, height));
                }
                return destination;
            }
            catch (Exception ex)
            {
                if (CaptureErrorLog.ShouldLog(ex.Message, out int suppressed))
                {
                    Logger.Log.Error(
                        $"GDI capture failed: {ex.Message}" +
                        CaptureErrorLog.SuppressionSuffix(suppressed));
                }
                throw;
            }
        }

        /// <summary>
        /// GDI retains no frame and copies the screen once per rectangle.
        /// Dialogue capture already logs failures.
        /// </summary>
        public FrameCopy TryCopyFromLastFrame(ReadOnlySpan<Rectangle> regions, Span<byte> destination)
        {
            int need = FrameRegions.BytesFor(regions);
            if (destination.Length < need) throw new ArgumentException("The destination is smaller than the rectangles.", nameof(destination));
            int at = 0;
            foreach (Rectangle r in regions)
            {
                Bitmap shot = BitmapPool.Default.Rent(r.Width, r.Height, PixelFormat.Format32bppArgb);
                try
                {
                    using (Graphics g = Graphics.FromImage(shot))
                    {
                        g.CopyFromScreen(r.X, r.Y, 0, 0, r.Size);
                    }
                    BitmapData bits = shot.LockBits(new Rectangle(0, 0, r.Width, r.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        int rowBytes = r.Width * FrameRegions.BytesPerPixel;
                        unsafe
                        {
                            for (int row = 0; row < r.Height; row++)
                            {
                                new ReadOnlySpan<byte>((byte*)bits.Scan0 + (long)row * bits.Stride, rowBytes).CopyTo(destination.Slice(at, rowBytes));
                                at += rowBytes;
                            }
                        }
                    }
                    finally
                    {
                        shot.UnlockBits(bits);
                    }
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is System.Runtime.InteropServices.ExternalException
                                           || ex is InvalidOperationException)
                {
                    return FrameCopy.NoFrame;
                }
                finally
                {
                    BitmapPool.Default.Return(shot);
                }
            }
            return FrameCopy.Copied;
        }

        public void Dispose() { }
    }
}
