using System;
using Rectangle = System.Drawing.Rectangle;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;
using Size = OpenCvSharp.Size;

namespace GI_Subtitles.Services.Rendering
{
    // A picture with holes: the game itself shows through everywhere except at its letters.
    internal sealed class ScenePatch
    {
        private Rectangle[] _rows;
        private byte[] _previous;
        internal Rectangle Bounds { get; private set; }
        internal WriteableBitmap Picture { get; private set; }

        internal bool Read(Mat frame, DialogueSpot spot)
        {
            var rows = spot.Body;
            var bounds = rows.Length == 0 ? Rectangle.Empty : rows.Aggregate(Rectangle.Union);
            int pad = rows.Length == 0 ? 0 : (int)Math.Clamp(spot.RowHeight / 3, 4, 32);
            bounds.Inflate(pad, pad);
            bounds.Intersect(new Rectangle(0, 0, frame.Width, frame.Height));
            bounds.Width &= ~1;
            bounds.Height &= ~1;
            if (bounds.Width < 8 || bounds.Height < 8)
            {
                Picture = null;
                _rows = null;
                return true;
            }
            using var crop = new Mat(frame, new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height));
            bool same = Bounds == bounds && _rows == rows;
            if (Unchanged(crop, same)) return false;
            Bounds = bounds;
            _rows = rows;
            if (spot.RowHeight < 16)
            {
                Picture = null;
                return true;
            }

            // Work at half resolution. A pixel of feathering then hides both the outline and fractional DPI offsets.
            var size = new Size(bounds.Width / 2, bounds.Height / 2);
            using var source = new Mat();
            Cv2.Resize(crop, source, size, interpolation: InterpolationFlags.Area);
            using var gray = new Mat();
            Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
            using var body = new Mat(size, MatType.CV_8UC1, Scalar.Black);
            foreach (var row in rows)
            {
                var cut = Rectangle.Intersect(row, bounds);
                if (cut.Width < 2 || cut.Height < 2) continue;
                Cv2.Rectangle(body, new Rect((cut.X - bounds.X) / 2, (cut.Y - bounds.Y) / 2, cut.Width / 2, cut.Height / 2), Scalar.White, -1);
            }
            int radius = Math.Clamp((int)Math.Round(spot.RowHeight / 25), 2, 6);
            using var element = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(4 * radius + 3, 4 * radius + 3));
            using var mask = new Mat();
            using var bright = new Mat();
            Cv2.MorphologyEx(gray, mask, MorphTypes.TopHat, element);
            // Fine stems can be only one source pixel wide. Threshold before averaging them away.
            using var original = new Mat();
            Cv2.CvtColor(crop, original, ColorConversionCodes.BGR2GRAY);
            // Games print from dim grey to white. The letters are what stands out of their own row.
            Cv2.MinMaxLoc(gray, out _, out double brightest, out _, out _, body);
            double level = Cv2.Mean(gray, body).Val0;
            using var loose = new Mat();
            Cv2.Threshold(original, loose, 42, 255, ThresholdTypes.Binary);
            Cv2.Threshold(original, original, Math.Clamp(level + (brightest - level) * .55, 70, 167), 255, ThresholdTypes.Binary);
            Cv2.Resize(original, bright, size, interpolation: InterpolationFlags.Area);
            Cv2.Threshold(bright, bright, 0, 255, ThresholdTypes.Binary);
            using var strokes = mask.Clone();
            Cv2.Threshold(mask, mask, 29, 255, ThresholdTypes.Binary);
            Cv2.BitwiseAnd(mask, bright, mask);
            Cv2.BitwiseAnd(mask, body, mask);
            double ink = Cv2.CountNonZero(mask) / (double)Math.Max(1, Cv2.CountNonZero(body));
            var colour = Cv2.Mean(source, mask);
            // Do not switch back and forth when a bright object moves through the row.
            bool tracking = same && Picture != null;
            if (ink < .018 || ink > (tracking ? .44 : .36) || Cv2.Mean(gray, body).Val0 > 195 ||
                Math.Max(Math.Abs(colour.Val0 - colour.Val1), Math.Abs(colour.Val0 - colour.Val2)) > (tracking ? 68 : 52))
            {
                Picture = null;
                return true;
            }

            using var ahead = new Mat(size, MatType.CV_8UC1, Scalar.Black);
            if (spot.Typing)
            {
                // The next letters come after the last ones, and those are still fading in.
                Ahead(ahead, mask, (int)(spot.RowHeight / 2));
                Cv2.BitwiseAnd(ahead, body, ahead);
                Cv2.Resize(loose, bright, size, interpolation: InterpolationFlags.Area);
                Cv2.Threshold(bright, bright, 0, 255, ThresholdTypes.Binary);
                using var faint = new Mat();
                Cv2.Threshold(strokes, faint, 9, 255, ThresholdTypes.Binary);
                Cv2.BitwiseAnd(faint, bright, faint);
                Cv2.BitwiseAnd(faint, ahead, faint);
                Cv2.BitwiseOr(mask, faint, mask);
            }

            using var grow = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(radius * 2 + 1, radius * 2 + 1));
            Cv2.Dilate(mask, mask, grow);
            using var known = new Mat();
            Cv2.CvtColor(source, known, ColorConversionCodes.BGR2BGRA);
            if (source.Channels() == 4)
            {
                bright.SetTo(Scalar.White);
                Cv2.InsertChannel(bright, known, 3);
            }
            known.SetTo(Scalar.All(0), mask);
            using var fill = Fill(known, 4);
            using var alpha = new Mat();
            if (spot.Typing)
            {
                // Between two captures the game can reveal another word. Copy the clean gaps too until it stops.
                Cv2.BitwiseNot(mask, bright);
                known.CopyTo(fill, bright);
                Cv2.BitwiseOr(mask, ahead, mask);
            }
            Cv2.Blur(mask, alpha, new Size(3, 3));
            alpha.ConvertTo(alpha, -1, 1.65);
            Cv2.BitwiseAnd(alpha, body, alpha);
            using var opacity = new Mat();
            Cv2.Merge(new[] { alpha, alpha, alpha, alpha }, opacity);
            Cv2.Multiply(fill, opacity, fill, 1.0 / 255);
            Cv2.InsertChannel(alpha, fill, 3);
            if (Picture == null || Picture.PixelWidth != fill.Width || Picture.PixelHeight != fill.Height)
                Picture = new WriteableBitmap(fill.Width, fill.Height, 96, 96, PixelFormats.Pbgra32, null);
            Picture.WritePixels(new(0, 0, fill.Width, fill.Height), fill.Data, (int)(fill.Height * fill.Step()), (int)fill.Step());
            return true;
        }

        // From a little before the last letter to the end of its row, and the rows under it. Everything while no letter is found.
        private static void Ahead(Mat ahead, Mat letters, int height)
        {
            using var points = new Mat();
            Cv2.FindNonZero(letters, points);
            if (points.Empty())
            {
                ahead.SetTo(Scalar.White);
                return;
            }
            int bottom = Cv2.BoundingRect(points).Bottom, top = Math.Max(0, bottom - height);
            using var row = new Mat(letters, new Rect(0, top, letters.Width, bottom - top));
            Cv2.FindNonZero(row, points);
            int front = Math.Max(0, Cv2.BoundingRect(points).Right - height * 2);
            int above = Math.Max(0, top - height / 4);
            Cv2.Rectangle(ahead, new Rect(front, above, ahead.Width - front, ahead.Height - above), Scalar.White, -1);
            if (bottom < ahead.Height) Cv2.Rectangle(ahead, new Rect(0, bottom, ahead.Width, ahead.Height - bottom), Scalar.White, -1);
        }

        private unsafe bool Unchanged(Mat crop, bool same)
        {
            int height = crop.Height, stride = crop.Width * (int)crop.ElemSize(), length = stride * height;
            if (_previous?.Length != length)
            {
                _previous = new byte[length];
                same = false;
            }
            byte* data = (byte*)crop.Data;
            long step = crop.Step();
            for (int y = 0; y < height; y++)
            {
                var now = new ReadOnlySpan<byte>(data + y * step, stride);
                var last = _previous.AsSpan(y * stride, stride);
                if (now.SequenceEqual(last)) continue;
                now.CopyTo(last);
                same = false;
            }
            return same;
        }

        // Push premultiplied colours and the fraction of known pixels down together.
        // Pull the surrounding colour back only in proportion to the missing weight.
        private static Mat Fill(Mat source, int levels)
        {
            using var small = new Mat();
            Cv2.Resize(source, small, new Size((source.Width + 1) / 2, (source.Height + 1) / 2), interpolation: InterpolationFlags.Area);
            using var coarse = levels == 1 ? null : Fill(small, levels - 1);
            // A dense paragraph can leave a single sample in a cell. Dividing by that tiny weight exaggerates colour noise.
            if (coarse == null) Cv2.Blur(small, small, new Size(3, 3));
            using var coverage = new Mat();
            using var weights = new Mat();
            Cv2.ExtractChannel(small, coverage, 3);
            if (coarse != null) Cv2.BitwiseNot(coverage, coverage);
            Cv2.Merge(new[] { coverage, coverage, coverage, coverage }, weights);
            if (coarse == null) Cv2.Divide(small, weights, small, 255);
            else
            {
                Cv2.Multiply(coarse, weights, coarse, 1.0 / 255);
                Cv2.Add(small, coarse, small);
            }
            var result = new Mat();
            Cv2.Resize(small, result, source.Size());
            return result;
        }
    }
}
