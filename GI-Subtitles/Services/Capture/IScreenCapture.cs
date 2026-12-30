using System;
using System.Drawing;

namespace GI_Subtitles.Services.Capture
{
    public enum FrameCopy
    {
        Copied,
        NoFrame,
        /// <summary>
        /// If any rectangle falls outside this output, discard the entire result.
        /// </summary>
        OutsideOutput,
    }

    /// <summary>Store rectangles consecutively with no row padding.</summary>
    public static class FrameRegions
    {
        public const int BytesPerPixel = 4;

        public static int BytesFor(Rectangle region) => checked(region.Width * region.Height * BytesPerPixel);

        public static int BytesFor(ReadOnlySpan<Rectangle> regions)
        {
            int total = 0;
            foreach (Rectangle r in regions)
            {
                if (r.Width <= 0 || r.Height <= 0) throw new ArgumentException("A rectangle to copy must not be empty.", nameof(regions));
                total = checked(total + BytesFor(r));
            }
            return total;
        }
    }

    public interface IScreenCapture : IDisposable
    {
        /// <summary>
        /// Use a pooled destination in the OCR loop to avoid large allocations on every tick.
        /// </summary>
        Bitmap CaptureRegion(int x, int y, int width, int height);

        /// <summary>
        /// The destination must cover the region. Format32bppArgb matches Windows BGRA8 bytes.
        /// A null result means no frame was available.
        /// </summary>
        Bitmap CaptureRegionInto(int x, int y, int width, int height, Bitmap destination);

        /// <summary>
        /// Call on the capture thread with screen pixel coordinates. Read the packed BGRA rows only on Copied.
        /// DXGI reuses one frame without waiting. Limit GDI requests because each rectangle needs a screen copy.
        /// </summary>
        FrameCopy TryCopyFromLastFrame(ReadOnlySpan<Rectangle> regions, Span<byte> destination);

        bool HoldsFrame { get; }

        bool IsAvailable { get; }
    }
}
