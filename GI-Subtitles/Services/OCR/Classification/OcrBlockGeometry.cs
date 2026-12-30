using System.Drawing;
using GI_Subtitles.Models;
using PaddleOCRSharp;

namespace GI_Subtitles.Services.OCR.Classification
{
    // Use identical bounds across classifiers to prevent layout shifts when switching games.
    internal static class OcrBlockGeometry
    {
        // Rotated boxes need all four corners. Missing corners produce an empty rectangle.
        internal static TextBlockInfo ToTextBlockInfo(TextBlock block, bool isNpc)
        {
            float minX = float.MaxValue, minY = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue;

            if (block.BoxPoints != null && block.BoxPoints.Length >= 4)
            {
                for (int i = 0; i < 4; i++)
                {
                    if (block.BoxPoints[i].X < minX) minX = block.BoxPoints[i].X;
                    if (block.BoxPoints[i].Y < minY) minY = block.BoxPoints[i].Y;
                    if (block.BoxPoints[i].X > maxX) maxX = block.BoxPoints[i].X;
                    if (block.BoxPoints[i].Y > maxY) maxY = block.BoxPoints[i].Y;
                }
            }
            else
            {
                minX = minY = 0;
                maxX = maxY = 0;
            }

            return new TextBlockInfo
            {
                Text = block.Text,
                BoxPoints = block.BoxPoints != null ? (PointF[])block.BoxPoints.Clone() : new PointF[4],
                BoundingRect = new RectangleF(minX, minY, maxX - minX, maxY - minY),
                IsNpcText = isNpc,
                Confidence = block.Score
            };
        }

        /// <summary>Vertical centre of a block, in image-space pixels.</summary>
        internal static float CentreY(TextBlockInfo block)
            => block.BoundingRect.Top + block.BoundingRect.Height / 2f;
    }
}
