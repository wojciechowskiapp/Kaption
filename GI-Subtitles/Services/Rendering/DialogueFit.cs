using System;
using Rect = System.Windows.Rect;

namespace GI_Subtitles.Services.Rendering
{
    // One measurement per finished line, regardless of how often the reader saw it.
    internal sealed class DialogueSize(double rowHeight)
    {
        private double _oldest, _middle, _latest;
        internal double RowHeight { get; private set; } = rowHeight;

        internal void Finish(double height)
        {
            if (height > 0) (_oldest, _middle, _latest) = (_middle, _latest, height);
        }

        internal bool StartLine(double firstRead)
        {
            // A line already complete on the first read can count now. Otherwise use the last three.
            Span<double> rows = firstRead > 0 ? [_middle, _latest, firstRead] : [_oldest, _middle, _latest];
            if (rows[0] == 0) return false;
            rows.Sort();
            if (rows[2] > rows[0] * 1.15 || Math.Abs(rows[1] - RowHeight) <= RowHeight * .15) return false;
            RowHeight = rows[1];
            return true;
        }
    }

    /// <summary>Letters and width of a translation that stands in for the game's line.</summary>
    public static class DialogueFit
    {
        // A read box is this much taller than the font size of the letters in it.
        internal const double RowToFontSize = 1.3;
        private const double Stretch = 1.15;

        /// <summary>As much of the read area as a text may take: the game leaves its edges free too.</summary>
        public const double WidestShare = 0.95;

        // Touching a row's edge is no sign that the player wants the row covered.
        public static bool LiesOn(Rect panel, Rect line, double rowHeight)
        {
            var both = Rect.Intersect(panel, line);
            return !both.IsEmpty && both.Width > 0 && both.Height >= rowHeight / 3;
        }

        /// <summary>Use the same face size throughout the conversation. Give a longer translation more room to wrap.</summary>
        public static (double Size, double TextWidth) Choose(double lineWidth, int rows, double rowHeight, double own, double widest,
            Func<double, double, SubtitleContentMeasure> measure)
        {
            double game = Math.Floor(rowHeight / RowToFontSize), usual = OverlayStyle.Default.Size;
            // As large as the game's letters. A player who chose smaller ones gets them smaller here by as much.
            double size = own < usual ? Math.Max(OverlayStyle.MinSize, Math.Floor(game * own / usual)) : Math.Max(own, game);
            foreach (double width in new[] { lineWidth, lineWidth * Stretch })
                if (width < widest && measure(size, width).Lines <= rows) return (size, width);
            return (size, widest);
        }
    }
}
