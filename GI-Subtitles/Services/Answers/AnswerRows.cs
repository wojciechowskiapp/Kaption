using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace GI_Subtitles.Services.Answers
{
    /// <summary>One text box the read found, in screen pixels.</summary>
    public readonly record struct AnswerReadBox(string Text, Rectangle Bounds);

    /// <summary>A band of letter ink in the menu's text column (screen rows, bottom exclusive).</summary>
    public readonly record struct AnswerInkBand(int Top, int Bottom);

    // Null text means OCR missed visible ink.
    public readonly record struct AnswerRow(Rectangle Bounds, string Text)
    {
        /// <summary>The rows of print a wrapped answer was put together from.</summary>
        public IReadOnlyList<AnswerRow> Lines { get; init; }
        public bool IsUnread => Text == null;
    }

    public sealed record AnswerRowSet(IReadOnlyList<AnswerRow> Rows, bool Numbered)
    {
        public static readonly AnswerRowSet Empty = new(Array.Empty<AnswerRow>(), false);
    }

    // Preserve unread rows as dashes so later choices keep their screen numbers.
    public static class AnswerRows
    {
        // In Genshin design pixels, wrapped lines are 4–10 px apart
        // and separate options at least 22 px apart.
        private const double WrapGapLines = 0.6;

        // Strip icons misread as letters but keep periods in choices like "...Fine."
        private static readonly char[] LeadingArtefacts =
        {
            '☐', '▸', '●', '○', '■', '□', '•', '‣', '►', '▶',
            '>', '|', '*', '#', '+', '-', '@', '©', '®',
        };

        // The box and masked panels use screen pixels.
        // Scale manifest line height and padding by the UI scale.
        public static AnswerRowSet Build(IReadOnlyList<AnswerReadBox> boxes, IReadOnlyList<AnswerInkBand> bands,
            Rectangle box, double lineHeight, double pillPad, IReadOnlyList<Rectangle> ownPanels)
        {
            if (lineHeight <= 0) return AnswerRowSet.Empty;
            double wrapGap = WrapGapLines * lineHeight;

            var lines = SameLines(boxes);
            AddUnreadBands(lines, bands, box);
            lines.Sort((a, b) => a.Bounds.Top.CompareTo(b.Bounds.Top));
            var rows = JoinWrapped(lines, wrapGap, lineHeight);
            if (rows.Count == 0) return AnswerRowSet.Empty;

            return new AnswerRowSet(rows, IsCountCertain(rows, bands, box, lineHeight, pillPad, ownPanels));
        }

        /// <summary>How many rows of print these boxes make.</summary>
        public static int Lines(IReadOnlyList<Models.TextBlockInfo> boxes) =>
            SameLines([.. boxes.Select(b => new AnswerReadBox(b.Text, Rectangle.Round(b.BoundingRect)))]).Count;

        public static string CleanText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            int i = 0;
            while (i < text.Length && (char.IsWhiteSpace(text[i]) || Array.IndexOf(LeadingArtefacts, text[i]) >= 0)) i++;
            return text[i..].TrimEnd();
        }

        // Boxes on one screen line (more than half the smaller box's height shared) are one piece of text, left to right.
        private static List<AnswerRow> SameLines(IReadOnlyList<AnswerReadBox> boxes)
        {
            var items = new List<AnswerReadBox>(boxes?.Count ?? 0);
            if (boxes != null)
            {
                foreach (var b in boxes)
                {
                    string text = CleanText(b.Text);
                    if (text.Length > 0 && b.Bounds.Height > 0) items.Add(b with { Text = text });
                }
            }
            items.Sort((a, b) => a.Bounds.Top.CompareTo(b.Bounds.Top));

            var lines = new List<AnswerRow>(items.Count);
            var parts = new List<AnswerReadBox>();
            for (int i = 0; i < items.Count;)
            {
                parts.Clear();
                parts.Add(items[i]);
                Rectangle bounds = items[i].Bounds;
                int j = i + 1;
                for (; j < items.Count; j++)
                {
                    var next = items[j].Bounds;
                    int shared = Math.Min(bounds.Bottom, next.Bottom) - Math.Max(bounds.Top, next.Top);
                    if (shared * 2 <= Math.Min(bounds.Height, next.Height)) break;
                    parts.Add(items[j]);
                    bounds = Rectangle.Union(bounds, next);
                }
                parts.Sort((a, b) => a.Bounds.Left.CompareTo(b.Bounds.Left));
                lines.Add(new AnswerRow(bounds, parts.Count == 1 ? parts[0].Text : string.Join(" ", parts.ConvertAll(p => p.Text))));
                i = j;
            }
            return lines;
        }

        // Merge aligned wraps and nearby unread lines.
        // If any line is missing, never translate a partial choice.
        private static List<AnswerRow> JoinWrapped(List<AnswerRow> lines, double wrapGap, double lineHeight)
        {
            var rows = new List<AnswerRow>(lines.Count);
            foreach (var line in lines)
            {
                if (rows.Count > 0)
                {
                    var last = rows[^1];
                    if (line.Bounds.Top - last.Bounds.Bottom < wrapGap &&
                        (last.IsUnread || line.IsUnread || Math.Abs(line.Bounds.Left - last.Bounds.Left) <= lineHeight))
                    {
                        string text = last.IsUnread || line.IsUnread ? null : last.Text + " " + line.Text;
                        rows[^1] = new AnswerRow(Rectangle.Union(last.Bounds, line.Bounds), text) { Lines = text == null ? null : [.. last.Lines ?? [last], line] };
                        continue;
                    }
                }
                rows.Add(line);
            }
            return rows;
        }

        private static void AddUnreadBands(List<AnswerRow> lines, IReadOnlyList<AnswerInkBand> bands, Rectangle box)
        {
            if (bands == null || bands.Count == 0) return;
            var (left, right) = Column(lines, box);
            int readCount = lines.Count;
            foreach (var band in bands)
            {
                if (band.Bottom <= band.Top || Covered(band, lines, readCount)) continue;
                lines.Add(new AnswerRow(Rectangle.FromLTRB(left, band.Top, right, band.Bottom), null));
            }
        }

        // Require half the band so padding from a neighbouring OCR box cannot hide a missed line.
        private static bool Covered(AnswerInkBand band, List<AnswerRow> lines, int count)
        {
            for (int i = 0; i < count; i++)
            {
                int shared = Math.Min(lines[i].Bounds.Bottom, band.Bottom) - Math.Max(lines[i].Bounds.Top, band.Top);
                if (shared * 2 >= band.Bottom - band.Top) return true;
            }
            return false;
        }

        private static (int left, int right) Column(IReadOnlyList<AnswerRow> read, Rectangle box)
        {
            int left = int.MaxValue, right = int.MinValue;
            foreach (var row in read)
            {
                if (row.IsUnread) continue;
                left = Math.Min(left, row.Bounds.Left);
                right = Math.Max(right, row.Bounds.Right);
            }
            return left <= right ? (left, right) : (box.Left, box.Right);
        }

        // Hide numbers if the menu could extend above the crop, a gap could
        // hold another option or a panel masks the column.
        private static bool IsCountCertain(List<AnswerRow> rows, IReadOnlyList<AnswerInkBand> bands, Rectangle box,
            double lineHeight, double pillPad, IReadOnlyList<Rectangle> ownPanels)
        {
            // Genshin and WuWa gaps reach 53 and 52 px respectively, rising to at least 98 and 130 px with one choice missing.
            // Two line heights plus padding give thresholds of 78 and 64 px.
            double maxGap = 2 * lineHeight + pillPad;

            int top = rows[0].Bounds.Top;
            if (bands != null)
                foreach (var band in bands)
                    if (band.Bottom > band.Top) top = Math.Min(top, band.Top);
            if (top - box.Top <= maxGap) return false;

            for (int i = 1; i < rows.Count; i++)
                if (rows[i].Bounds.Top - rows[i - 1].Bounds.Bottom > maxGap) return false;

            if (ownPanels != null && ownPanels.Count > 0)
            {
                var (left, right) = Column(rows, box);
                var column = Rectangle.FromLTRB(left, top - (int)Math.Ceiling(maxGap), right, box.Bottom);
                foreach (var panel in ownPanels)
                    if (panel.IntersectsWith(column)) return false;
            }
            return true;
        }
    }
}
