using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using GI_Subtitles.Models;
using OpenCvSharp;
using PaddleOCRSharp;
using Size = System.Drawing.Size;

namespace GI_Subtitles.Services.Answers
{
    /// <summary>
    /// The reader is fast for one picture size, the dialogue area's. A menu is taller than that, so its part of the screen is cut into
    /// strips that stand side by side on one such picture. Neighbours overlap, and a row counts only in the strip that holds it whole.
    /// </summary>
    public readonly record struct AnswerTiles(Size Area, Size Canvas, double Scale, int Count, int Step, int Overlap)
    {
        // The reader shrinks a big picture, so a small part of the screen is drawn larger on it.
        private static readonly double[] Scales = [1.5, 1, .85, .75, .65];

        public static bool TryFit(Size area, Size canvas, double lineHeight, out AnswerTiles tiles)
        {
            tiles = default;
            if (area.Width <= 0 || area.Height <= 0) return false;
            int overlap = (int)Math.Ceiling(lineHeight * 2.5);
            foreach (double scale in Scales)
            {
                int strip = (int)(canvas.Height / scale), step = strip - overlap;
                if (step <= 0) continue;
                int count = area.Height <= strip ? 1 : 1 + (int)Math.Ceiling((area.Height - strip) / (double)step);
                if (count * Math.Ceiling(area.Width * scale) > canvas.Width || scale > 1 && count > 1) continue;
                tiles = new(area, canvas, scale, count, step, overlap);
                return true;
            }
            return false;
        }

        private int Column => (int)Math.Ceiling(Area.Width * Scale);

        public Mat Draw(Mat area)
        {
            var canvas = new Mat(Canvas.Height, Canvas.Width, area.Type(), Scalar.All(0));
            for (int i = 0; i < Count; i++)
            {
                int top = i * Step, height = Math.Min(area.Height - top, (int)(Canvas.Height / Scale));
                using var strip = new Mat(area, new Rect(0, top, area.Width, height));
                using var place = new Mat(canvas, new Rect(i * Column, 0, Math.Min(Column, Canvas.Width - i * Column), Math.Clamp((int)(height * Scale), 1, Canvas.Height)));
                Cv2.Resize(strip, place, place.Size(), interpolation: Scale > 1 ? InterpolationFlags.Cubic : InterpolationFlags.Area);
            }
            return canvas;
        }

        /// <summary>What was read, in pixels of the area.</summary>
        public List<TextBlockInfo> Boxes(IEnumerable<TextBlock> read)
        {
            var boxes = new List<TextBlockInfo>();
            foreach (var block in read ?? [])
            {
                if (block?.BoxPoints is not { Length: > 0 } points || string.IsNullOrWhiteSpace(block.Text)) continue;
                double left = points.Min(p => p.X), right = points.Max(p => p.X), top = points.Min(p => p.Y), bottom = points.Max(p => p.Y);
                int i = Math.Clamp((int)((left + right) / 2 / Column), 0, Count - 1);
                double y = i * Step, middle = y + (top + bottom) / 2 / Scale;
                if (i > 0 && middle < y + Overlap / 2.0 || i < Count - 1 && middle >= y + Step + Overlap / 2.0) continue;
                boxes.Add(new TextBlockInfo
                {
                    Text = block.Text,
                    BoundingRect = RectangleF.FromLTRB((float)((left - i * Column) / Scale), (float)(y + top / Scale),
                        (float)((right - i * Column) / Scale), (float)(y + bottom / Scale)),
                });
            }
            return boxes;
        }
    }
}
