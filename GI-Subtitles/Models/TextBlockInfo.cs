using System.Drawing;
using System.Windows;

namespace GI_Subtitles.Models
{
    // Positions are pixels relative to the captured bitmap, before conversion to screen coordinates.
    public class TextBlockInfo
    {
        public string Text { get; set; }

        // Four corners in image pixels.
        public PointF[] BoxPoints { get; set; }

        public RectangleF BoundingRect { get; set; }

        public bool IsNpcText { get; set; }

        /// <summary>OCR confidence score (0.0 - 1.0).</summary>
        public float Confidence { get; set; }

    }
}
