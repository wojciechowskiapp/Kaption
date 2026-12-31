using System;
using System.Drawing;
using System.Linq;
using OpenCvSharp;
using Color = System.Windows.Media.Color;

namespace GI_Subtitles.Services.Answers
{
    /// <summary>What the game's own letters look like in one row: where they begin, their colour and the colour behind them.</summary>
    internal readonly record struct AnswerInk(int Start, bool Dark, Color Letters, Color Behind)
    {
        public static AnswerInk Of(Mat area, Rectangle row, string read, string text)
        {
            row.Intersect(new Rectangle(0, 0, area.Width, area.Height));
            if (row.Width < 8 || row.Height < 8) return new(row.Left, false, System.Windows.Media.Colors.White, System.Windows.Media.Colors.Black);
            using var part = new Mat(area, new Rect(row.X, row.Y, row.Width, row.Height));
            using var gray = new Mat();
            using var light = new Mat();
            Cv2.CvtColor(part, gray, ColorConversionCodes.BGRA2GRAY);
            double level = Cv2.Threshold(gray, light, 0, 255, ThresholdTypes.Otsu);
            Cv2.MinMaxLoc(gray, out double min, out double max);
            // Letters are the smaller share of their row. Dark ones stand only on something light: a bright pill with a dark edge
            // splits the same way, and there the letters are what is brighter still.
            bool more = Cv2.CountNonZero(light) > light.Total() / 2;
            bool dark = more && Cv2.Mean(gray, light).Val0 > 165;
            if (more && !dark) level = Cv2.Threshold(gray, light, (Cv2.Mean(gray, light).Val0 + max) / 2, 255, ThresholdTypes.Binary);
            using var core = new Mat();
            using var behind = new Mat();
            if (dark)
            {
                Cv2.BitwiseNot(light, light);
                Cv2.Threshold(gray, core, (level + min) / 2, 255, ThresholdTypes.BinaryInv);
            }
            else Cv2.Threshold(gray, core, (level + max) / 2, 255, ThresholdTypes.Binary);
            Cv2.BitwiseNot(light, behind);
            return new(row.Left + WordsBegin(light, read, text), dark, Mean(part, core), Mean(part, behind));
        }

        private static Color Mean(Mat part, Mat mask)
        {
            Scalar c = Cv2.Mean(part, mask);
            return Color.FromRgb((byte)c.Val2, (byte)c.Val1, (byte)c.Val0);
        }

        // The reader leaves a margin round what it found. A box that begins inside a stroke has cut through the game's icon,
        // and one read as "| Select" begins with a mark that is no part of the answer. The words begin after the next clear gap.
        private static int WordsBegin(Mat ink, string read, string text)
        {
            int height = ink.Height, look = Math.Min(ink.Width, height * 2);
            using var columns = new Mat();
            using var front = new Mat(ink, new Rect(0, 0, look, height));
            Cv2.Reduce(front, columns, ReduceDimension.Row, ReduceTypes.Max, -1);
            columns.GetArray(out byte[] filled);
            string first = new([.. (read ?? "").Where(char.IsLetterOrDigit).Take(1)]);
            bool mark = (read ?? "").TrimStart() is { Length: > 0 } t && !char.IsLetterOrDigit(t[0]) && text?.Length > 0 && char.IsLetterOrDigit(text[0]) && first.Length > 0;
            int start = Next(filled, 0, true);
            bool cut = start <= Math.Max(1, height / 16);
            for (int skipped = 0; skipped < 2 && (cut || mark || Solid(ink, filled, start)); skipped++)
            {
                int from = start, end;
                // Strokes that nearly touch belong to one sign.
                do
                {
                    end = Next(filled, from, false);
                    from = Next(filled, end, true);
                } while (from < look && from - end < height * .12);
                if (from >= look || end - start > height * 1.4) break;
                start = from;
                cut = mark = false;
            }
            return start >= look ? 0 : start;
        }

        private static int Next(byte[] filled, int from, bool ink)
        {
            while (from < filled.Length && filled[from] > 0 != ink) from++;
            return from;
        }

        // An icon is a wide, nearly solid patch. No letter is.
        private static bool Solid(Mat ink, byte[] filled, int start)
        {
            int end = Next(filled, start, false);
            if (end - start < ink.Height * .4) return false;
            using var sign = new Mat(ink, new Rect(start, 0, end - start, ink.Height));
            using var points = new Mat();
            Cv2.FindNonZero(sign, points);
            var box = Cv2.BoundingRect(points);
            return points.Total() >= box.Width * box.Height * .62;
        }
    }
}
