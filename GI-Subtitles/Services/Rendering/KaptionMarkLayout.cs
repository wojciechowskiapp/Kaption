using System;
using System.Windows;

namespace GI_Subtitles.Services.Rendering
{
    // Use DIPs and reserve the right padding for the mark so it never covers the last line.
    public static class KaptionMarkLayout
    {
        /// <summary>The mark's side: 14 DIPs under small subtitles, 16 under large ones.</summary>
        public const double MinSide = 14, MaxSide = 16;
        /// <summary>Side per DIP of subtitle size: the default size 22 gives a 15 DIP mark.</summary>
        public const double SidePerSize = 0.66;
        public const double Gap = 4;
        /// <summary>A line's height over its em size, close enough for every face the overlay offers.</summary>
        public const double LineFactor = 1.33;
        public const double Opacity = 0.9;

        public static double Side(int subtitleSize) => Math.Clamp(Math.Round(subtitleSize * SidePerSize), MinSide, MaxSide);

        public static double Column(int subtitleSize) => Side(subtitleSize) + 2 * Gap;

        // Omit the mark when the panel has no room.
        public static Rect Box(Rect panel, int subtitleSize, Thickness padding, double textSize)
        {
            double side = Side(subtitleSize);
            if (panel.IsEmpty || padding.Right < side || panel.Width < padding.Left + padding.Right || panel.Height < side + 2)
                return Rect.Empty;
            double x = panel.Right - padding.Right + (padding.Right - side) / 2;
            double lastLineCentre = panel.Bottom - padding.Bottom - Math.Max(1, textSize) * LineFactor / 2;
            double y = Math.Clamp(lastLineCentre - side / 2, panel.Top + 1, panel.Bottom - side - 1);
            return new Rect(Math.Round(x), Math.Round(y), side, side);
        }
    }
}
