using System;
using System.Collections.Generic;
using System.Drawing;

namespace GI_Subtitles.Services.Rendering
{
    // Pad is measured in DIPs from the dialogue top to the top of a one-line panel. Window margins apply on both sides.
    // Above the dialogue a longer subtitle grows up, under it and inside it down. Across the dialogue's top edge
    // the panel keeps the same share of its height above that edge, so a dropped panel stays where it was dropped.
    public static class OverlayPlacement
    {
        private static double ShareAbove(double pad, double referenceWindowHeight) => Math.Clamp(-pad / referenceWindowHeight, 0, 1);

        public static bool GrowsUpward(double pad, double referenceWindowHeight) => ShareAbove(pad, referenceWindowHeight) > 0.5;

        public static double WindowTop(double regionTop, double pad, double referenceWindowHeight, double windowHeight) =>
            regionTop + pad - ShareAbove(pad, referenceWindowHeight) * (windowHeight - referenceWindowHeight);

        // Limit growth before the screen edge pushes the panel over the dialogue.
        public static double Room(double regionTop, double regionHeight, double pad, double referenceWindowHeight, double screenTop, double screenBottom)
        {
            if (pad >= 0) return Math.Max(0, screenBottom - regionTop - Math.Min(pad, Math.Max(0, regionHeight)));
            double above = ShareAbove(pad, referenceWindowHeight);
            double room = (regionTop - screenTop) / above;
            return Math.Max(0, above < 1 ? Math.Min(room, (screenBottom - regionTop) / (1 - above)) : room);
        }

        public static int PadFor(double windowTop, double windowHeight, double regionTop, double referenceWindowHeight)
        {
            double top = windowTop - regionTop;
            if (top >= 0) return (int)Math.Round(top);
            if (top + windowHeight <= 0) return (int)Math.Round(top + windowHeight - referenceWindowHeight);
            return (int)Math.Round(top * referenceWindowHeight / windowHeight);
        }

        // For games spanning monitors, use the screen containing the tracked
        // window's center, then the frame's top-left corner.
        public static int MonitorFor(IReadOnlyList<Rectangle> monitors, Point frameTopLeft, Rectangle? gameClient)
        {
            if (monitors == null) return -1;
            if (gameClient is Rectangle c)
            {
                int onGame = IndexHolding(monitors, new Point(c.X + c.Width / 2, c.Y + c.Height / 2));
                if (onGame >= 0) return onGame;
            }
            return IndexHolding(monitors, frameTopLeft);
        }

        private static int IndexHolding(IReadOnlyList<Rectangle> monitors, Point p)
        {
            for (int i = 0; i < monitors.Count; i++)
                if (monitors[i].Contains(p)) return i;
            return -1;
        }

        // Saving and restoring a drag must use the same center in DIPs,
        // the game center when present or the monitor center.
        public static double CentreDip(Rectangle monitor, double scale, Rectangle? gameClient)
        {
            if (gameClient is Rectangle c)
            {
                int centre = c.X + c.Width / 2;
                if (centre >= monitor.Left && centre < monitor.Right) return centre / scale;
            }
            return monitor.Left / scale + monitor.Width / scale / 2;
        }

        // Recenter only if no monitor contains the panel's midpoint.
        // Preserve intentional moves to another monitor.
        public static int ReachablePad(IReadOnlyList<Rectangle> monitors, double scale, double centre, int pad)
        {
            double middle = (centre + pad) * scale;
            foreach (Rectangle m in monitors)
                if (middle >= m.Left && middle < m.Right) return pad;
            return 0;
        }

        public static double WindowLeft(double centre, double width, int padHorizontal) => centre - width / 2 + padHorizontal;

        public static int HorizontalPadFor(double left, double centre, double width) => (int)Math.Round(left - (centre - width / 2));
    }
}
