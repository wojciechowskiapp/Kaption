using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using GI_Subtitles.Models;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Services.Translation;
using OpenCvSharp;
using PaddleOCRSharp;

namespace GI_Subtitles.Services.Answers
{
    /// <summary>One answer on the screen with its translation. Places are in pixels of the part of the screen that was read.</summary>
    public sealed class AnswerLine : IDisposable
    {
        // The pill lights up under the pointer and scenery moves behind it. The letters keep their shape.
        private const double SameLetters = .6;

        private readonly Mat _letters = new();
        private readonly Rectangle _firstRow;
        private readonly string _read;

        private AnswerLine(AnswerRow row, AnswerMatch match, List<TextBlockInfo> boxes, Mat area)
        {
            (Match, Bounds, Rows) = (match, row.Bounds, AnswerRows.Lines(boxes));
            // One row can be read in pieces that differ by a few pixels in height.
            var top = boxes.MinBy(b => b.BoundingRect.Top).BoundingRect;
            var first = boxes.Where(b => Math.Min(b.BoundingRect.Bottom, top.Bottom) - Math.Max(b.BoundingRect.Top, top.Top) > top.Height / 2).MinBy(b => b.BoundingRect.Left);
            (_firstRow, _read) = (Rectangle.Round(first.BoundingRect), first.Text);
            Ink = AnswerInk.Of(area, _firstRow, _read, match.EnText);
            Left = Ink.Start;
            Spot.Take(new DetectedTextResult { DialogueBlocks = boxes }, match.EnText, area.Width);
            using var part = new Mat(area, Cut(area));
            Cv2.CvtColor(part, _letters, ColorConversionCodes.BGRA2GRAY);
        }

        public AnswerMatch Match { get; }
        public Rectangle Bounds { get; }
        /// <summary>Every row of the read, the ones left in English too.</summary>
        public IReadOnlyList<Rectangle> Menu { get; private set; } = [];
        public int Rows { get; }
        /// <summary>Where the words begin, behind the game's icon.</summary>
        public int Left { get; private set; }
        /// <summary>The height of a row of this menu's print.</summary>
        public double RowHeight { get; private set; }
        internal DialogueSpot Spot { get; } = new() { NameBeside = true };
        internal ScenePatch Patch { get; } = new();

        /// <summary>Follows what moves behind the letters. On the UI thread: it owns the picture.</summary>
        internal void Refresh(Mat area)
        {
            Ink = AnswerInk.Of(area, _firstRow, _read, Match.EnText);
            if (!Ink.Dark) Patch.Read(area, Spot);
        }

        /// <summary>The game's letters: their colour tells a chosen or an important answer from the others.</summary>
        internal AnswerInk Ink { get; private set; }

        private Rect Cut(Mat area)
        {
            var cut = Rectangle.Intersect(Bounds, new Rectangle(0, 0, area.Width, area.Height));
            return new Rect(cut.X, cut.Y, Math.Max(1, cut.Width), Math.Max(1, cut.Height));
        }

        public bool StandsIn(Mat area)
        {
            using var part = new Mat(area, Cut(area));
            if (part.Size() != _letters.Size()) return false;
            using var gray = new Mat();
            Cv2.CvtColor(part, gray, ColorConversionCodes.BGRA2GRAY);
            Cv2.MeanStdDev(gray, out _, out Scalar spread);
            if (spread.Val0 < 4) return false; // one flat colour correlates with anything
            using var likeness = new Mat();
            Cv2.MatchTemplate(gray, _letters, likeness, TemplateMatchModes.CCoeffNormed);
            return likeness.At<float>(0, 0) >= SameLetters;
        }

        public bool IsSameAs(AnswerLine other) => other.Match.Key == Match.Key &&
            Math.Abs(other.Bounds.X - Bounds.X) + Math.Abs(other.Bounds.Y - Bounds.Y) <= Bounds.Height / 4;

        /// <summary>The answers in a read. Text that is no known answer stays as the game shows it.</summary>
        public static List<AnswerLine> Find(Mat area, AnswerTiles tiles, OCRResult read, AnswerMatcher matcher,
            IReadOnlyList<AnswerCandidate> expected, double lineHeight, Rectangle dialogue = default, bool measured = false)
        {
            // Answers can stand beside the line, never at its left.
            var names = Rectangle.FromLTRB(dialogue.Left, dialogue.Top, dialogue.Left + (int)(dialogue.Width * .62), dialogue.Bottom);
            var boxes = tiles.Boxes(read?.TextBlocks);
            boxes.RemoveAll(b => names.Contains((int)b.BoundingRect.Left, (int)(b.BoundingRect.Top + b.BoundingRect.Height / 2)));
            // The key or the pad's button of the answer in hand stands well apart from it: "X   Um, sorry...".
            static bool Beside(TextBlockInfo a, TextBlockInfo b) => a != b &&
                Math.Abs(a.BoundingRect.Top + a.BoundingRect.Bottom - b.BoundingRect.Top - b.BoundingRect.Bottom) < b.BoundingRect.Height;
            // Only what stands first in its row, and never a digit: "Take 5 apples."
            List<TextBlockInfo> Without(double rowsApart, int letters) => [.. boxes.Where(b => b.Text.Trim().Length > letters || b.Text.Any(char.IsDigit) ||
                boxes.Exists(t => Beside(t, b) && t.BoundingRect.Left < b.BoundingRect.Left) ||
                !boxes.Exists(t => t.Text.Trim().Length > 2 && Beside(t, b) && t.BoundingRect.Left - b.BoundingRect.Right > b.BoundingRect.Height * rowsApart))];
            boxes = Without(.8, 2);
            (AnswerRowSet, AnswerMatch[]) Known(List<TextBlockInfo> from)
            {
                var built = matcher.Apart(AnswerRows.Build([.. from.Select(b => new AnswerReadBox(b.Text, Rectangle.Round(b.BoundingRect)))], [],
                    new Rectangle(System.Drawing.Point.Empty, tiles.Area), lineHeight, 0, []), expected);
                return (built, matcher.MatchAll(built, expected, lineHeight));
            }
            var (rows, matches) = Known(boxes);
            // The game's bubble beside an answer can pass for a letter too. It goes only when that finds more, and never a word: "No" turns an answer round.
            if (!boxes.Exists(b => b.Text.Trim() is "I" or "A" or "a") && Without(-.5, 1) is var words && words.Count < boxes.Count && Known(words) is var (wordRows, wordMatches) &&
                wordMatches.Count(m => m.Translation != null) > matches.Count(m => m.Translation != null))
                (boxes, rows, matches) = (words, wordRows, wordMatches);
            var lines = new List<AnswerLine>();
            Rectangle[] menuRows = [.. rows.Rows.Select(r => r.Bounds)];
            for (int i = 0; i < matches.Length; i++)
            {
                if (string.IsNullOrEmpty(matches[i].Translation) || matches[i].Translation == matches[i].EnText) continue;
                var row = rows.Rows[i];
                var own = boxes.Where(b => row.Bounds.Contains((int)(b.BoundingRect.X + b.BoundingRect.Width / 2), (int)(b.BoundingRect.Y + b.BoundingRect.Height / 2))).ToList();
                // "Don't leave" cut by the edge would pass for "leave". A measured place ends where the game's own column does.
                if (!measured && own.Exists(b => b.BoundingRect.Left < 3 || b.BoundingRect.Right > tiles.Area.Width - 3)) continue;
                var line = new AnswerLine(row, matches[i], own, area) { Menu = menuRows };
                if (line.Spot.Known) lines.Add(line);
                else line.Dispose();
            }
            // A menu has one column and one size of print. The reads of its rows differ by a few pixels.
            foreach (var line in lines)
            {
                var menu = lines.Where(l => Math.Abs(l.Left - line.Left) <= lineHeight * 2.5).ToList();
                line.RowHeight = Middle(menu.Where(l => l.Rows > 1 == line.Rows > 1).Select(l => l.Spot.RowHeight));
            }
            var starts = lines.Select(line => (int)Middle(lines.Where(l => Math.Abs(l.Left - line.Left) <= lineHeight * 2.5).Select(l => (double)l.Left))).ToArray();
            for (int i = 0; i < lines.Count; i++) lines[i].Left = starts[i];
            return lines;
        }

        private static double Middle(IEnumerable<double> values)
        {
            var sorted = values.Order().ToArray();
            return sorted[sorted.Length / 2];
        }

        public void Dispose() => _letters.Dispose();
    }
}
