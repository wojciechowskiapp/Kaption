using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using GI_Subtitles.Models;

namespace GI_Subtitles.Services.OCR.Classification
{
    /// <summary>
    /// The game's own short words in the read area, such as "Playing" and "Lv.90". Read as a part of the dialogue they hide which
    /// line it is until most of it is typed. They were in 450 of 510 reads of a Genshin session.
    /// </summary>
    public static class StrayWords
    {
        private const int LineLetters = 10; // a button or a counter has fewer

        // In heights of a row. Words of one row stand closer than the first, and the next row of a centred line can begin half a
        // word to the left of the row above. Rows of one line stand about a third of a height apart.
        private const float MostGapBeside = 3, MostGapBelow = 1.2f;

        private readonly record struct Row(List<TextBlockInfo> Words, RectangleF Box)
        {
            public bool IsLong => Words.Sum(Letters) >= LineLetters;
            public bool HasLongPiece => Words.Exists(b => Letters(b) >= LineLetters);

            private static int Letters(TextBlockInfo b) => b.Text.Count(char.IsLetterOrDigit);
        }

        public static DetectedTextResult WithoutStrayWords(this DetectedTextResult read, int areaWidth)
        {
            float middle = areaWidth / 2f;
            var rows = Rows(read.DialogueBlocks);
            // An answer to choose starts right of the middle. The line never does.
            var line = rows.Where(r => r.IsLong && r.Box.Left < middle).ToList();
            if (line.Count == 0) return read;

            float top = line.Min(r => r.Box.Top);
            var stray = rows.Where(r => (!r.IsLong || r.Box.Left > middle && !r.HasLongPiece) && !(r.Box.Left <= middle && r.Box.Right >= middle)
                // What stands above on the left can be the line itself, still being typed.
                && (r.Box.Left > middle || r.Box.Top + r.Box.Height / 2 >= top)
                && !line.Exists(l => IsNear(l.Box, r.Box))).SelectMany(r => r.Words).ToHashSet();
            return stray.Count == 0 ? read
                : new DetectedTextResult { NpcBlocks = read.NpcBlocks, DialogueBlocks = read.DialogueBlocks.Where(b => !stray.Contains(b)).ToList() };
        }

        private static bool IsNear(RectangleF row, RectangleF word) =>
            Math.Max(row.Left - word.Right, word.Left - row.Right) <= MostGapBeside * row.Height
            && Math.Max(row.Top - word.Bottom, word.Top - row.Bottom) <= MostGapBelow * row.Height;

        private static List<Row> Rows(List<TextBlockInfo> blocks)
        {
            var rows = new List<Row>();
            foreach (var band in GeometryTextBlockClassifier.GroupIntoRowBands(blocks.Where(b => b.BoundingRect.Width > 0).ToList()))
            {
                int first = rows.Count;
                foreach (var word in band.OrderBy(b => b.BoundingRect.Left))
                {
                    if (rows.Count > first && word.BoundingRect.Left - rows[^1].Box.Right <= MostGapBeside * word.BoundingRect.Height)
                    {
                        rows[^1].Words.Add(word);
                        rows[^1] = rows[^1] with { Box = RectangleF.Union(rows[^1].Box, word.BoundingRect) };
                    }
                    else rows.Add(new Row([word], word.BoundingRect));
                }
            }
            return rows;
        }
    }
}
