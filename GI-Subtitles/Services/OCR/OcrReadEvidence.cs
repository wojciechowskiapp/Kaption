using System.Collections.Generic;
using GI_Subtitles.Models;

namespace GI_Subtitles.Services.OCR
{
    /// <summary>
    /// Colour OCR still reads fading text after it falls below 220 in the binary frame.
    /// Using that black frame as a baseline can leave subtitles visible through free roam.
    /// </summary>
    public static class OcrReadEvidence
    {
        /// <summary>
        /// Across 16 Genshin scenes, fades had lit fractions below 0.015
        /// and visible lines at least 0.05 (median 0.16).
        /// </summary>
        public const double MinLitFraction = 0.02;

        /// <summary>
        /// Divide lit pixels across the whole capture by the combined area of the body boxes.
        /// </summary>
        public static bool IsFaded(int litPixels, double bodyBoxArea) =>
            bodyBoxArea > 0 && litPixels < bodyBoxArea * MinLitFraction;

        public static double BodyArea(IEnumerable<TextBlockInfo> bodyBlocks)
        {
            double area = 0;
            if (bodyBlocks == null) return 0;
            foreach (TextBlockInfo b in bodyBlocks)
                area += (double)b.BoundingRect.Width * b.BoundingRect.Height;
            return area;
        }
    }
}
