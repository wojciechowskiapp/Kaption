using System.Collections.Generic;
using GI_Subtitles.Models;
using OpenCvSharp;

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

        // New letters can change most of the picture. Only ink lost inside the words we read counts against them.
        internal static bool Replaced(Mat read, Mat latest, List<TextBlockInfo> rows)
        {
            if (latest == null || rows is not { Count: > 0 }) return false;
            if (read.Size() != latest.Size()) return true;
            int ink = 0, kept = 0;
            using var common = new Mat();
            foreach (var row in rows)
            {
                var box = System.Drawing.Rectangle.Intersect(System.Drawing.Rectangle.Truncate(row.BoundingRect),
                    new(0, 0, read.Width, read.Height));
                if (box.Width <= 0 || box.Height <= 0) continue;
                var area = new Rect(box.X, box.Y, box.Width, box.Height);
                using var then = new Mat(read, area);
                using var now = new Mat(latest, area);
                Cv2.BitwiseAnd(then, now, common);
                ink += Cv2.CountNonZero(then);
                kept += Cv2.CountNonZero(common);
            }
            return kept * 2 < ink && !IsFaded(ink, BodyArea(rows));
        }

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
