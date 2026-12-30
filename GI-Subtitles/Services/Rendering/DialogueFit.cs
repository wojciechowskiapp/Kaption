using System;
using Rect = System.Windows.Rect;

namespace GI_Subtitles.Services.Rendering
{
    /// <summary>Letters and width of a translation that stands in for the game's line.</summary>
    public static class DialogueFit
    {
        // A read box is this much taller than the font size of the letters in it.
        private const double RowToFontSize = 1.3;
        private const double Stretch = 1.15;

        /// <summary>As much of the read area as a text may take: the game leaves its edges free too.</summary>
        public const double WidestShare = 0.95;

        // Touching a row's edge is no sign that the player wants the row covered.
        public static bool LiesOn(Rect panel, Rect line, double rowHeight)
        {
            var both = Rect.Intersect(panel, line);
            return !both.IsEmpty && both.Width > 0 && both.Height >= rowHeight / 3;
        }

        /// <summary>
        /// Letters as large as the game's and never smaller than the player's own, the same for every line. The text is about as wide as the game's line and has no more rows,
        /// or else it takes the whole width. Only a text that would still need two rows more gets smaller letters.
        /// </summary>
        public static (double Size, double TextWidth) Choose(double lineWidth, int rows, double rowHeight, double own, double widest,
            Func<double, double, SubtitleContentMeasure> measure)
        {
            double top = Math.Max(own, Math.Floor(rowHeight / RowToFontSize));
            foreach (double width in new[] { Math.Min(lineWidth, widest), Math.Min(lineWidth * Stretch, widest) })
                if (measure(top, width).Lines <= rows) return (top, width);
            for (double size = top; size > own; size--)
                if (measure(size, widest).Lines <= rows + 1) return (size, widest);
            return (own, widest);
        }
    }
}
