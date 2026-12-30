using System;
using System.Collections.Generic;
using System.Drawing;
using GI_Subtitles.Core.Monitors;

namespace GI_Subtitles.Services.Validation
{
    /// <summary>
    /// Use physical virtual-desktop pixels throughout. Even a small overshoot can force every OCR tick onto GDI.
    /// A region drawn 14 px past the left edge triggered this on a single 2560×1440 display.
    /// </summary>
    public static class CaptureRegionBounds
    {
        /// <summary>Degenerate regions can cause division by zero downstream.</summary>
        public const int MinDimension = 8;

        /// <summary>
        /// Scale the 120×24 px minimum at 1080p by the screen's shorter side.
        /// An accidental drag must not replace a usable frame.
        /// </summary>
        public static bool HoldsDialogue(double width, double height, int screenShortSide) =>
            width * 1080 >= 120.0 * screenShortSide && height * 1080 >= 24.0 * screenShortSide;

        /// <summary>Never store the result if clipping leaves too little to capture.</summary>
        public static bool TryClamp(
            int x, int y, int width, int height,
            int desktopLeft, int desktopTop, int desktopWidth, int desktopHeight,
            out int clampedX, out int clampedY, out int clampedWidth, out int clampedHeight)
        {
            clampedX = x;
            clampedY = y;
            clampedWidth = width;
            clampedHeight = height;

            if (width <= 0 || height <= 0) return false;
            if (desktopWidth <= 0 || desktopHeight <= 0) return false;

            int desktopRight = desktopLeft + desktopWidth;
            int desktopBottom = desktopTop + desktopHeight;

            // Clipping origin and size independently would move the far edge.
            long left = Math.Max(x, desktopLeft);
            long top = Math.Max(y, desktopTop);
            long right = Math.Min((long)x + width, desktopRight);
            long bottom = Math.Min((long)y + height, desktopBottom);

            if (right - left < MinDimension) return false;
            if (bottom - top < MinDimension) return false;

            clampedX = (int)left;
            clampedY = (int)top;
            clampedWidth = (int)(right - left);
            clampedHeight = (int)(bottom - top);
            return true;
        }

        /// <summary>
        /// The typed frame without what no monitor shows. Across monitors it stays whole only where they leave no gap
        /// between its parts, otherwise the largest part is kept.
        /// </summary>
        internal static bool TryFitTypedFrame(int x, int y, int width, int height, IEnumerable<Rectangle> monitors, out Rectangle frame)
        {
            frame = Rectangle.Empty;
            Rectangle largest = Rectangle.Empty;
            long shown = 0;
            bool holds = false;
            foreach (var screen in monitors)
            {
                if (!TryClamp(x, y, width, height, screen.Left, screen.Top, screen.Width, screen.Height,
                        out int left, out int top, out int w, out int h)) continue;
                var part = new Rectangle(left, top, w, h);
                frame = frame.IsEmpty ? part : Rectangle.Union(frame, part);
                shown += Area(part);
                if (!HoldsDialogue(w, h, Math.Min(screen.Width, screen.Height))) continue;
                holds = true;
                if (Area(part) > Area(largest)) largest = part;
            }
            if (Area(frame) > shown) frame = largest;
            return holds;
        }

        private static long Area(Rectangle r) => (long)r.Width * r.Height;

        /// <summary>Tell the player when clipping adjusted the selection.</summary>
        public static bool WasClamped(
            int x, int y, int width, int height,
            int clampedX, int clampedY, int clampedWidth, int clampedHeight)
            => x != clampedX || y != clampedY || width != clampedWidth || height != clampedHeight;
    }
}
