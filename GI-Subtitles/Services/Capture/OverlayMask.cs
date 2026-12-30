using System.Collections.Generic;
using System.Drawing;

namespace GI_Subtitles.Services.Capture
{
    /// <summary>
    /// Black falls below the OCR threshold.
    /// Mask previous positions too because composition can lag the layout.
    /// </summary>
    public static class OverlayMask
    {
        /// <summary>
        /// Clip screen pixels to the captured rectangle and return frame-relative coordinates.
        /// </summary>
        public static List<Rectangle> Plan(Rectangle capture, IReadOnlyList<Rectangle> now, IReadOnlyList<Rectangle> before = null)
        {
            var fills = new List<Rectangle>();
            Add(fills, capture, now);
            Add(fills, capture, before);
            return fills;
        }

        private static void Add(List<Rectangle> fills, Rectangle capture, IReadOnlyList<Rectangle> areas)
        {
            if (areas == null) return;
            for (int i = 0; i < areas.Count; i++)
            {
                var hit = Rectangle.Intersect(capture, areas[i]);
                if (hit.Width <= 0 || hit.Height <= 0) continue;
                hit.Offset(-capture.X, -capture.Y);
                if (!fills.Contains(hit)) fills.Add(hit);
            }
        }

        public static int Apply(Bitmap frame, Rectangle capture, IReadOnlyList<Rectangle> now, IReadOnlyList<Rectangle> before = null)
        {
            if (frame == null) return 0;
            var fills = Plan(capture, now, before);
            if (fills.Count == 0) return 0;
            using (Graphics g = Graphics.FromImage(frame))
            {
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                foreach (var fill in fills) g.FillRectangle(Brushes.Black, fill);
            }
            return fills.Count;
        }
    }
}
