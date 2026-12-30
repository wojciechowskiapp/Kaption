using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using GI_Subtitles.Models;

namespace GI_Subtitles.Services.Rendering
{
    /// <summary>
    /// Where the game writes its dialogue, in pixels of the read area. The place is kept from line to line: reads differ by a few pixels
    /// and a line still being typed shows only its beginning, and neither may move the translation.
    /// </summary>
    public sealed partial class DialogueSpot
    {
        private const int MostRows = 4;
        private const int AnyLine = 6; // fewer letters than this say little about the line they are from

        private readonly record struct Row(RectangleF Box, int Letters);

        private string _english;
        private bool _known, _centreSure, _measured;
        private double _nameGap; // from the end of the name to the middle of the first row, 0 when no name was read
        private double? _nameEnd; // where the current line's name ends, when it was read
        private (double FirstRow, double RowHeight)? _elsewhere;
        private (double Centre, string English)? _otherCentre;

        public double Centre { get; private set; }
        /// <summary>The middle of the first row.</summary>
        public double FirstRow { get; private set; }
        public double RowHeight { get; private set; }

        /// <summary>Half the width of the current line around <see cref="Centre"/>, with the letters still to be typed.</summary>
        public double Half { get; private set; }
        public int Rows { get; private set; }
        /// <summary>The end of the current line's last row.</summary>
        public double Bottom { get; private set; }
        /// <summary>Where the current line begins, with the dark edge of its letters. It can stand a little higher than <see cref="FirstRow"/> says.</summary>
        public double Top { get; private set; }

        /// <summary>This game writes the speaker's name right before the first row: the translation starts at <see cref="Left"/> and grows to the right only.</summary>
        public bool NameBeside { get; init; }
        /// <summary>Where the current line starts and ends, with the letters still to be typed. Only with <see cref="NameBeside"/>.</summary>
        public double Left { get; private set; }
        public double Right { get; private set; }

        /// <summary>Nothing may be drawn above this: the speaker's name stands there.</summary>
        public double Ceiling => Math.Max(Math.Min(FirstRow - RowHeight * 0.75, Top), _nameEnd ?? (_nameGap > 0 ? FirstRow - _nameGap : double.MinValue));

        public bool Known => _known;

        /// <summary>The line that <see cref="Half"/>, <see cref="Rows"/>, <see cref="Top"/> and <see cref="Bottom"/> are about.</summary>
        public string English => _english;

        /// <summary>What the pack writes where the game prints a name a player chose, besides words in braces.</summary>
        public IReadOnlyList<string> Placeholders { get; init; } = [];

        /// <summary>Takes in a read of the line <paramref name="english"/>. True when anything changed.</summary>
        public bool Take(DetectedTextResult read, string english, double areaWidth)
        {
            string typed = Placeholders.Aggregate(english ?? "", (line, name) => line.Replace(name, "{name}", StringComparison.Ordinal));
            var rows = RowsOf(read?.DialogueBlocks, typed);
            if (rows.Count == 0) return false;
            var before = (Centre, FirstRow, RowHeight, Half, Rows, Top, Bottom, Ceiling, Left, Right);

            bool newLine = english != _english;
            var text = rows.Select(r => r.Box).Aggregate(RectangleF.Union);
            double first = Middle(rows[0].Box), height = Median(rows.Select(r => r.Box.Height));
            bool finished = rows.Sum(r => r.Letters) >= 0.97 * Expected(typed); // a few letters less move the middle of a long row
            double centre = text.X + text.Width / 2.0;

            if (_known && Same(first, height, (FirstRow, RowHeight)))
            {
                _elsewhere = null;
                if (finished) SettleCentre(centre, english);
            }
            else if (_known && !(newLine && Math.Abs(first - FirstRow) > 2 * RowHeight) && !(_elsewhere is { } seen && Same(first, height, seen)))
            {
                _elsewhere = (first, height); // the place waits for a second read, a new line's own size does not
                if (!newLine) return false;
            }
            else
            {
                _elsewhere = null;
                (FirstRow, RowHeight, Centre) = (first, height, finished ? centre : MiddleOfName(read, areaWidth));
                (_known, _centreSure, _nameGap, _otherCentre, newLine) = (true, finished, 0, null, true);
            }

            if (newLine) (_english, Half, Rows, Top, Bottom) = (english, 0, 0, FirstRow, 0);
            if (newLine) _nameEnd = null;
            Half = Math.Max(Half, Math.Max(Centre - text.Left, text.Right - Centre));
            Rows = Math.Max(Rows, Math.Max(rows.Count, NameBeside ? 1 : RowsToCome(rows, typed)));
            if (NameBeside) TakeFromTheLeft(rows, read, typed, height, areaWidth, newLine);
            Top = Math.Max(Math.Min(Top, text.Top - RowHeight / 8), FirstRow - RowHeight * 1.2);
            Bottom = Math.Max(Bottom, Math.Max(text.Bottom, FirstRow + RowHeight / 2 + (Rows - 1) * RowHeight * 1.3));
            foreach (var name in _elsewhere == null ? Boxes(read.NpcBlocks) : [])
                if (name.Bottom < FirstRow - RowHeight * 0.3 && name.Bottom > FirstRow - RowHeight * 3)
                {
                    _nameGap = _nameGap > 0 ? Math.Min(_nameGap, FirstRow - name.Bottom) : FirstRow - name.Bottom;
                    _nameEnd = Math.Max(_nameEnd ?? name.Bottom, name.Bottom);
                }
            return before != (Centre, FirstRow, RowHeight, Half, Rows, Top, Bottom, Ceiling, Left, Right);
        }

        // The rows below start half a row further left than the first one, right under the end of the name. Starting there from the first
        // read on keeps the translation still when they come. The name and the role can be two boxes, and either can be missing from a read.
        private void TakeFromTheLeft(List<Row> rows, DetectedTextResult read, string english, double height, double areaWidth, bool newLine)
        {
            var row = rows[0].Box;
            var ends = Boxes(read.NpcBlocks).Where(b => Math.Abs(Middle(b) - Middle(row)) < height / 2 && Math.Abs(row.Left - b.Right) < height).Select(b => (double)b.Right).ToList();
            double start = Math.Min(rows.Min(r => r.Box.Left), (ends.Count > 0 ? ends.Max() : row.Left) - height / 2), end = rows.Max(r => r.Box.Right);
            if (newLine) (Left, Right, _measured) = (start, end, false);
            else if (start < Left - height / 4) Left = start;

            // The part that is typed says how long the whole line will be. That is worked out once, and again only when the game types past it.
            double edge = areaWidth * DialogueFit.WidestShare;
            bool past = end > Right + height / 4;
            if (past) Right = end;
            if (_measured && !past || rows[0].Letters < 4 || edge <= Left) return;
            _measured = true;
            double whole = english.Length * (double)row.Width / Typed(english, rows[0].Letters);
            Right = Math.Max(Right, Math.Min(Left + whole, edge));
            Rows = Math.Max(Rows, Math.Clamp((int)Math.Ceiling(whole / (edge - Left) - 0.2), 1, MostRows));
        }

        // How far into the line its first letters reach, with the spaces and marks between them.
        private static int Typed(string english, int letters)
        {
            int at = 0;
            while (at < english.Length && letters > 0)
                if (char.IsLetterOrDigit(english[at++])) letters--;
            return at;
        }

        // The middle of a finished line is the middle of the dialogue. Lines set to the left end anywhere, so two different ones have to agree.
        private void SettleCentre(double centre, string english)
        {
            if (!_centreSure) (Centre, _centreSure) = (Math.Abs(centre - Centre) > RowHeight / 8 ? centre : Centre, true);
            else if (Math.Abs(centre - Centre) <= RowHeight) _otherCentre = null;
            else if (_otherCentre is { } other && Math.Abs(centre - other.Centre) <= RowHeight / 2 && other.English != english)
                (Centre, _otherCentre) = (centre, null);
            else if (_otherCentre?.English != english) _otherCentre = (centre, english);
        }

        private static bool Same(double first, double height, (double FirstRow, double RowHeight) place) =>
            Math.Abs(first - place.FirstRow) <= place.RowHeight / 2 && height / place.RowHeight is > 0.78 and < 1.28;

        // Speakers stand over the middle of the text. A name far from there belongs to a game that sets it to the left.
        private static double MiddleOfName(DetectedTextResult read, double areaWidth)
        {
            var names = Boxes(read.NpcBlocks).ToList();
            if (names.Count == 0) return areaWidth / 2;
            var name = names.Aggregate(RectangleF.Union);
            double middle = name.X + name.Width / 2.0;
            return Math.Abs(middle - areaWidth / 2) < areaWidth * 0.2 ? middle : areaWidth / 2;
        }

        // The game lays a row out in full before it types it, so the free space on the left says how long the row will be.
        private int RowsToCome(List<Row> rows, string english)
        {
            int letters = rows[0].Letters, all = Expected(english);
            double whole = 2 * (Centre - rows[0].Box.Left);
            if (rows.Count > 1 || letters < 4 || whole < rows[0].Box.Width) return rows.Count;
            double inRow = letters * whole / rows[0].Box.Width;
            return Math.Clamp((int)Math.Ceiling(all / inRow - 0.2), 1, 2);
        }

        /// <summary>The rows of this line, from the top. Other words in the area, such as a page around a video or a button, are left out.</summary>
        private static List<Row> RowsOf(IEnumerable<TextBlockInfo> blocks, string english)
        {
            string line = WithoutName(english);
            bool named = line.Length > 3 && line.Length < Letters(english).Length;
            var own = (blocks ?? []).Where(b => b.BoundingRect is { Width: > 0, Height: > 0 } && (Belongs(Letters(b.Text), line) || named && Belongs(line, Letters(b.Text))))
                .OrderBy(b => Middle(b.BoundingRect)).ToList();
            List<Row> rows = [], best = [];
            if (own.Count == 0) return rows;
            double height = Median(own.Select(b => b.BoundingRect.Height));
            // A button or an answer to choose can hold a word of the line. Only what stands near the rest of the line is part of it.
            // While the game types, the answer can be the longer one, so the block that begins the line comes first.
            var begins = own.Where(b => Letters(b.Text) is { Length: >= 4 } text && line.StartsWith(text[..4], StringComparison.Ordinal)).ToList();
            var all = (begins.Count > 0 ? begins : own).MaxBy(b => Letters(b.Text).Length).BoundingRect;
            foreach (var block in own.OrderBy(b => Apart(b.BoundingRect, all)).ToList())
                if (Apart(block.BoundingRect, all) > height * 4) own.Remove(block);
                else all = RectangleF.Union(all, block.BoundingRect);
            foreach (var block in own)
            {
                var row = new Row(block.BoundingRect, Letters(block.Text).Length);
                if (rows.Count > 0 && Middle(row.Box) - Middle(rows[^1].Box) < height / 2)
                    rows[^1] = new Row(RectangleF.Union(rows[^1].Box, row.Box), rows[^1].Letters + row.Letters); // pieces of one row
                else if (rows.Count == MostRows || rows.Count > 0 && row.Box.Top - rows[^1].Box.Bottom > height * 1.2)
                {
                    best = Fuller(best, rows);
                    rows = [row];
                }
                else rows.Add(row);
            }
            return Fuller(best, rows);

            static double Apart(RectangleF a, RectangleF b) => Math.Max(a.Left - b.Right, b.Left - a.Right);
            static List<Row> Fuller(List<Row> a, List<Row> b) => b.Sum(r => r.Letters) > a.Sum(r => r.Letters) ? b : a;
        }

        // The reader mistakes single letters, so most groups of three have to be there and not all.
        private static bool Belongs(string text, string line)
        {
            if (text.Length == 0 || line.Length == 0) return false;
            if (text.Length < AnyLine) return line.Contains(text, StringComparison.Ordinal);
            int found = 0, groups = text.Length - 2;
            for (int i = 0; i < groups; i++)
                if (line.AsSpan().IndexOf(text.AsSpan(i, 3), StringComparison.Ordinal) >= 0) found++;
            return found >= groups * 0.6 || text.Length <= 12 && HasWithOneMistake(line, text);
        }

        // The game writes the player's own name there.
        [GeneratedRegex(@"\{[^{}]*\}")]
        private static partial Regex NameToken();

        private static string WithoutName(string english) => Letters(NameToken().Replace(english ?? "", ""));

        // How many letters the line has on the screen, with a name of usual length.
        private static int Expected(string english) => WithoutName(english).Length + 6 * NameToken().Count(english ?? "");

        // One wrong letter spoils half the groups of a short word.
        private static bool HasWithOneMistake(string line, string word)
        {
            for (int at = 0; at + word.Length <= line.Length; at++)
            {
                int wrong = 0;
                for (int i = 0; i < word.Length && wrong < 2; i++)
                    if (line[at + i] != word[i]) wrong++;
                if (wrong < 2) return true;
            }
            return false;
        }

        private static string Letters(string text) =>
            string.IsNullOrEmpty(text) ? "" : string.Concat(text.Where(char.IsLetterOrDigit)).ToLowerInvariant();

        private static IEnumerable<RectangleF> Boxes(IEnumerable<TextBlockInfo> blocks) =>
            (blocks ?? []).Select(b => b.BoundingRect).Where(b => b is { Width: > 0, Height: > 0 });

        private static double Middle(RectangleF box) => box.Top + box.Height / 2.0;

        private static double Median(IEnumerable<float> values)
        {
            var sorted = values.Order().ToList();
            return sorted[sorted.Count / 2];
        }
    }
}
