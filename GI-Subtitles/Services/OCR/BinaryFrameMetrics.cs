using System;
using OpenCvSharp;

namespace GI_Subtitles.Services.OCR
{
    public static class BinaryFrameMetrics
    {
        private const int MinimumReferencePixels = 8192;
        private const int ForegroundScale = 5;

        internal static unsafe double? Change(Mat current, int foreground, Mat previous, Mat diff)
        {
            if (previous == null) return null;
            if (current.Size() != previous.Size() || current.Type() != previous.Type()) return double.PositiveInfinity;
            int pixels = current.Rows * current.Cols;
            // On a standing line avoid writing a full difference image on all three comparisons.
            if (current.Type() == MatType.CV_8UC1 && current.IsContinuous() && previous.IsContinuous())
            {
                bool same = new ReadOnlySpan<byte>(current.DataPointer, pixels)
                    .SequenceEqual(new ReadOnlySpan<byte>(previous.DataPointer, pixels));
                GC.KeepAlive(current);
                GC.KeepAlive(previous);
                if (same) return 0;
            }
            Cv2.Absdiff(current, previous, diff);
            return NormalizedChangeRatio(Cv2.CountNonZero(diff), foreground, Cv2.CountNonZero(previous), pixels);
        }

        /// <summary>
        /// Scale by visible text so padding on 4K and ultrawide displays cannot hide glyph changes.
        /// The 5× factor and absolute floor suppress antialiasing noise.
        /// </summary>
        public static double NormalizedChangeRatio(
            int changedPixels,
            int currentForegroundPixels,
            int previousForegroundPixels,
            int totalPixels)
        {
            if (changedPixels <= 0 || totalPixels <= 0)
                return 0;

            long foreground = Math.Max(currentForegroundPixels, previousForegroundPixels);
            long reference = Math.Max(
                Math.Min(totalPixels, MinimumReferencePixels),
                foreground * ForegroundScale);
            reference = Math.Min(totalPixels, Math.Max(1, reference));
            return changedPixels / (double)reference;
        }
    }
}
