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

        private readonly record struct Row(RectangleF Box, int Letters, bool BeginsLine);

        // A shorter line, such as "Yes.", can also be an answer to choose somewhere else on the screen.
        private const int SureLetters = 8;

        private string _english;
        private double _nameGap;
        private DetectedTextResult _lastRead;
        private (double FirstRow, double RowHeight)? _elsewhere;
        private string _speaker;
        private double _coveredRight, _coveredBottom;
        private double? _middle; // of the last finished line, while Centre is only a guess
        private bool _guessed;

        public double Centre { get; private set; }
        /// <summary>The middle of the first row.</summary>
        public double FirstRow { get; private set; }
        public double RowHeight { get; private set; }
        internal double FinishedRowHeight { get; private set; }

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
        public double Ceiling { get; private set; }

        public bool Known => _english != null;

        /// <summary>The line that <see cref="Half"/>, <see cref="Rows"/>, <see cref="Top"/> and <see cref="Bottom"/> are about.</summary>
        public string English => _english;

        /// <summary>The rows to cover. Empty while a new line stands above the old line's <see cref="Ceiling"/>: its next read confirms the place.</summary>
        internal Rectangle[] Body { get; private set => field = [.. value.Where(b => b is { Width: > 0, Height: > 0 })]; } = [];
        internal bool Typing { get; private set; }

        /// <summary>What the pack writes where the game prints a name a player chose, besides words in braces.</summary>
        public IReadOnlyList<string> Placeholders { get; init; } = [];

        /// <summary>Takes in a read of the line <paramref name="english"/>. True when anything changed.</summary>
        public bool Take(DetectedTextResult read, string english, double areaWidth)
        {
            var previous = _lastRead;
            _lastRead = read;
            string typed = Placeholders.Aggregate(english ?? "", (line, name) => line.Replace(name, "{name}", StringComparison.Ordinal));
            var rows = RowsOf(read?.DialogueBlocks, typed);
            if (rows.Count == 0) return false;
            var text = rows.Select(r => r.Box).Aggregate(RectangleF.Union);
            var heights = rows.Select(r => r.Box.Height).Order().ToArray();
            double first = Middle(rows[0].Box), height = heights[heights.Length / 2];
            bool newLine = english != _english;
            bool newPlace = !Known;
            int expected = Expected(typed);
            int letters = rows.Sum(r => r.Letters);
            bool finished = letters >= .97 * expected;
            if (Known && !Same(first, height, (FirstRow, RowHeight)))
            {
                // One or two missing rows make the next one look like a different layout.
                if (!newLine && first > FirstRow && first < FirstRow + RowHeight * 3 && !rows[0].BeginsLine) return false;
                // More than a row away, the old place cannot cover the line. With every letter in this read no row is missing,
                // and a still picture is not read again to confirm the place.
                bool sure = newLine && finished && letters >= SureLetters && Math.Abs(first - FirstRow) > RowHeight * 1.2;
                newPlace = sure || _elsewhere is { } seen && Same(first, height, seen);
                if (newLine && !newPlace && previous != null && previous != read)
                {
                    var earlier = RowsOf(previous.DialogueBlocks, typed);
                    newPlace = earlier.Count > 0 && Same(first, height, (Middle(earlier[0].Box), earlier[0].Box.Height));
                }
                if (!newPlace)
                {
                    _elsewhere = (first, height);
                    if (!newLine) return false;
                }
            }
            else _elsewhere = null;

            // Enough to place the translation can still leave the last word half typed.
            bool complete = letters >= expected || finished && HasEnding(read, typed, rows[^1].Box);
            // The cover needs the taller of two rows. For type, give both rows equal weight.
            if (newLine) FinishedRowHeight = 0;
            if (complete) FinishedRowHeight = (height + heights[(heights.Length - 1) / 2]) / 2;
            // The line on the screen keeps its place. The next one takes the measured middle.
            if (newLine && !newPlace && _guessed && _middle is { } middle) (Centre, _guessed) = (middle, false);
            if (newLine || newPlace) _middle = null;
            if (finished) _middle = text.Left + text.Width / 2;
            if (!newPlace && !newLine)
            {
                // A later read can uncover more English. It never sets the type or its origin again.
                if (text.Right <= _coveredRight && text.Bottom <= _coveredBottom &&
                    (NameBeside || 2 * Centre - text.Left <= _coveredRight))
                {
                    if (Typing && complete) SetBody(rows, true);
                    else CoverMore(rows);
                    return false;
                }
                if (NameBeside) Right = Math.Max(Right, text.Right);
                else Half = Math.Max(Half, Math.Max(Centre - text.Left, text.Right - Centre));
                Rows = Math.Max(Rows, rows.Count);
                if (text.Bottom > _coveredBottom) Bottom = text.Bottom + RowHeight / 4;
                if (Typing) SetBody(rows, complete);
                else CoverMore(rows);
                RememberExtent();
                return true;
            }

            if (newPlace)
            {
                _elsewhere = null;
                _nameGap = 0;
                FirstRow = first;
                RowHeight = height;
                Centre = finished ? text.Left + text.Width / 2 : MiddleOfName(read, areaWidth);
                _guessed = !finished;
            }
            _english = english;
            // While the place waits for its second read, the name may already stand at the new one.
            _nameGap = Boxes(read.NpcBlocks).Where(b => b.Bottom < FirstRow - RowHeight * .3 && b.Bottom > FirstRow - RowHeight * 3)
                .Select(b => FirstRow - b.Bottom).DefaultIfEmpty(_nameGap).Min();
            Top = Math.Max(Math.Min(FirstRow - RowHeight * .625, text.Top - RowHeight / 8), FirstRow - RowHeight * 1.2);
            Ceiling = Math.Max(Math.Min(FirstRow - RowHeight * .75, Top), _nameGap > 0 ? FirstRow - _nameGap : double.MinValue);
            double half = Math.Max(Centre - text.Left, text.Right - Centre);
            if (newPlace || half > Half || Half - half > RowHeight) Half = half;
            if (NameBeside)
            {
                double column = rows.Count > 1 && Math.Abs(rows[1].Box.Left - rows[0].Box.Left) < height ? rows[1].Box.Left : rows[0].Box.Left;
                if (newPlace || read.NpcName != _speaker || Math.Abs(column - Left) > height / 8) Left = column;
                _speaker = read.NpcName;
                // The game centres the name and the whole column together, even before the last row appears.
                double margin = Boxes(read.NpcBlocks).Select(b => b.Left).DefaultIfEmpty(0).Min();
                double end = margin > 0 ? areaWidth - margin : areaWidth * DialogueFit.WidestShare;
                Right = Math.Max(Left, finished ? text.Right : Math.Max(text.Right, end));
            }
            double width = NameBeside ? Right - Left : Half * 2;
            Rows = rows.Count;
            if (!finished && width > 0)
            {
                double advance = rows[0].Box.Width / Math.Max(1, rows[0].Letters);
                double whole = expected * Math.Clamp(advance, RowHeight * .32, RowHeight * .55);
                Rows = Math.Max(Rows, Math.Clamp((int)Math.Ceiling(whole / width - .1), 1, MostRows));
            }
            Bottom = Math.Max(text.Bottom, FirstRow + RowHeight * (.6 + (Rows - 1) * 1.2));
            SetBody(rows, complete);
            RememberExtent();
            return true;
        }

        private static bool HasEnding(DetectedTextResult read, string typed, RectangleF last)
        {
            string line = WithoutName(typed);
            return line.Length >= 4 && read.DialogueBlocks.Any(b => b.BoundingRect.Right == last.Right &&
                b.BoundingRect.IntersectsWith(last) && Letters(b.Text).EndsWith(line[^4..], StringComparison.Ordinal));
        }

        // Reads of one line differ by a few pixels and can miss a row. The cover never gives anything back before the next line,
        // so it settles after a few reads.
        private void CoverMore(List<Row> rows)
        {
            if (NameBeside && Body.Length == 1 && rows.Skip(1).Any(r => r.Box.Left < Body[0].Left))
            {
                SetBody(rows, !Typing); // beside the first row stands the name
                return;
            }
            var body = Body.ToList();
            double edge = RowHeight / 5;
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i].Box;
                bool afterName = NameBeside && i == 0;
                int at = body.FindIndex(b => Math.Min(b.Bottom, row.Bottom) - Math.Max(b.Top, row.Top) > row.Height / 2);
                if (at >= 0 && (afterName || body[at].Left <= row.Left) && body[at].Right >= row.Right && body[at].Bottom >= row.Bottom - edge) continue;
                // The game still adds letters to the line that looked finished. Take their whole room at once.
                double right = at >= 0 && body[at].Right >= row.Right ? row.Right : Math.Max(row.Right + RowHeight * 4, NameBeside ? Right : Centre + Half);
                var more = Box(afterName ? Math.Max(Left, row.Left - edge) : row.Left - edge, Math.Max(Ceiling, row.Top), right, row.Bottom);
                if (more.Width <= 0 || more.Height <= 0) continue;
                if (at < 0) body.Add(more);
                else body[at] = Rectangle.Union(body[at], more);
            }
            if (!body.SequenceEqual(Body)) Body = [.. body];
        }

        private static Rectangle Box(double left, double top, double right, double bottom) =>
            Rectangle.FromLTRB((int)Math.Floor(left), (int)Math.Floor(top), (int)Math.Ceiling(right), (int)Math.Ceiling(bottom));

        // Keep the mask still through small differences between reads. Until the last letters arrive,
        // protect the space the game has already laid out for them, including the line break.
        private void SetBody(List<Row> rows, bool finished)
        {
            Typing = !finished;
            int top = (int)Math.Ceiling(Math.Max(Ceiling, rows[0].Box.Top));
            double edge = RowHeight / 5;
            if (finished)
            {
                Body = rows.Select((r, i) => Box(NameBeside && i == 0 ? Math.Max(Left, r.Box.Left - edge) : r.Box.Left - edge,
                    Math.Ceiling(Math.Max(Ceiling, r.Box.Top)), r.Box.Right + RowHeight * .7, r.Box.Bottom)).ToArray(); // full stops come after the last letter
                return;
            }
            double left = NameBeside ? Left : Centre - Half, right = NameBeside ? Right : Centre + Half, bottom = Bottom;
            double start = rows.Skip(NameBeside ? 1 : 0).Select(r => (double)r.Box.Left).DefaultIfEmpty(left).Min();
            double end = rows.Max(r => r.Box.Right), low = rows.Max(r => r.Box.Bottom);
            if (end > right) right = end + edge;
            if (low > bottom) bottom = low + edge;
            double lower = start < left ? start - edge : left;
            double second = rows.Count > 1 ? Math.Max(rows[1].Box.Top, rows[0].Box.Bottom) : bottom;
            // The name stands before the first row only.
            Body = NameBeside && lower < left && second < bottom
                ? [Box(left, top, right, second), Box(lower, second, right, bottom)]
                : [Box(NameBeside ? left : lower, top, right, bottom)];
        }

        // Include padding and room already taken by a longer translation before asking for another layout.
        internal void RememberExtent(double right = 0, double bottom = 0)
        {
            _coveredRight = Math.Max(right, NameBeside ? Right : Centre + Half);
            _coveredBottom = Math.Max(bottom, Bottom);
        }

        private static bool Same(double first, double height, (double FirstRow, double RowHeight) place) =>
            Math.Abs(first - place.FirstRow) <= place.RowHeight / 2 && height / place.RowHeight is > 0.65 and < 1.55;

        // Speakers stand over the middle of the text. A name far from there belongs to a game that sets it to the left.
        private static double MiddleOfName(DetectedTextResult read, double areaWidth)
        {
            var names = Boxes(read.NpcBlocks).ToList();
            if (names.Count == 0) return areaWidth / 2;
            var name = names.Aggregate(RectangleF.Union);
            double middle = name.X + name.Width / 2.0;
            return Math.Abs(middle - areaWidth / 2) < areaWidth * 0.2 ? middle : areaWidth / 2;
        }

        /// <summary>The rows of this line, from the top. Other words in the area, such as a page around a video or a button, are left out.</summary>
        private List<Row> RowsOf(IEnumerable<TextBlockInfo> blocks, string english)
        {
            string line = WithoutName(english);
            bool named = line.Length > 3 && line.Length < Letters(english).Length;
            var own = (blocks ?? []).Where(b => b.BoundingRect is { Width: > 0, Height: > 0 } && Fits(Letters(b.Text)))
                .OrderBy(b => Middle(b.BoundingRect)).ToList();
            bool Fits(string text) => Belongs(text, line) || named && Belongs(line, text) ||
                NameBeside && line.Length >= AnyLine && (text.Contains(line[..AnyLine], StringComparison.Ordinal) ||
                    text.Length is >= 4 and <= 12 && line.StartsWith(text[..3], StringComparison.Ordinal));
            List<Row> rows = [], best = [];
            if (own.Count == 0) return rows;
            double height = own.Select(b => b.BoundingRect.Height).Order().ElementAt(own.Count / 2);
            // A button or an answer to choose can hold a word of the line. Only what stands near the rest of the line is part of it.
            // While the game types, the answer can be the longer one, so the block that begins the line comes first.
            var begins = own.Where(b => Letters(b.Text) is { Length: >= 4 } text && line.StartsWith(text[..4], StringComparison.Ordinal)).ToList();
            var all = (begins.Count > 0 ? begins : own).MaxBy(b => Letters(b.Text).Length).BoundingRect;
            foreach (var block in own.OrderBy(b => Apart(b.BoundingRect, all)).ToList())
                if (Apart(block.BoundingRect, all) > height * 4) own.Remove(block);
                else all = RectangleF.Union(all, block.BoundingRect);
            foreach (var block in own)
            {
                var row = new Row(block.BoundingRect, Letters(block.Text).Length, begins.Contains(block));
                if (rows.Count > 0 && row.Letters == 1 && row.Box.Top - rows[^1].Box.Bottom > height / 2) continue;
                if (rows.Count > 0 && Middle(row.Box) - Middle(rows[^1].Box) < height / 2)
                    rows[^1] = new Row(RectangleF.Union(rows[^1].Box, row.Box), rows[^1].Letters + row.Letters, rows[^1].BeginsLine || row.BeginsLine);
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
    }
}
