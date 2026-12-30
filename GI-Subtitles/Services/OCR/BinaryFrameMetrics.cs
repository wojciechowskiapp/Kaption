using System;

namespace GI_Subtitles.Services.OCR
{
    public static class BinaryFrameMetrics
    {
        private const int MinimumReferencePixels = 8192;
        private const int ForegroundScale = 5;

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
