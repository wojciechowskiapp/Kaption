using System;
using OpenCvSharp;

namespace GI_Subtitles.Services.Answers
{
    /// <summary>
    /// Tells a part of the screen with new writing from one that was read already. Thin strokes make the picture of the writing,
    /// so scenery that moves behind it hardly counts.
    /// </summary>
    public sealed class AnswerCue : IDisposable
    {
        private const int Cell = 24;

        private readonly Mat _now = new(), _read = new();
        private Rect _place;

        /// <summary>How much writing appeared, went or moved since the last read, as a share of the writing there is (0 to 1).</summary>
        public double Look(Mat area, Rect place)
        {
            using var gray = new Mat();
            using var strokes = new Mat();
            using var small = new Mat();
            Cv2.Resize(area, small, new Size(Math.Max(1, area.Width / 3), Math.Max(1, area.Height / 3)), interpolation: InterpolationFlags.Area);
            Cv2.CvtColor(small, gray, ColorConversionCodes.BGRA2GRAY);
            using var element = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
            // Light letters on a dark panel, or dark ones on a phone's light bubble.
            Cv2.MorphologyEx(gray, strokes, MorphTypes.Gradient, element);
            Cv2.Threshold(strokes, strokes, 70, 255, ThresholdTypes.Binary);
            Cv2.Resize(strokes, _now, new Size(Math.Max(1, area.Width / Cell), Math.Max(1, area.Height / Cell)), interpolation: InterpolationFlags.Area);
            if (_read.Empty() || place != _place || _read.Size() != _now.Size()) return 1;
            using var change = new Mat();
            Cv2.Absdiff(_now, _read, change);
            Cv2.Threshold(change, change, 40, 255, ThresholdTypes.Tozero);
            double writing = Math.Max(Cv2.Sum(_now).Val0, Cv2.Sum(_read).Val0);
            return writing < 255 ? 0 : Math.Min(1, Cv2.Sum(change).Val0 / writing);
        }

        /// <summary>The picture of the last look goes to the reader.</summary>
        public void Read(Rect place)
        {
            _now.CopyTo(_read);
            _place = place;
        }

        public void Dispose()
        {
            _now.Dispose();
            _read.Dispose();
        }
    }
}
