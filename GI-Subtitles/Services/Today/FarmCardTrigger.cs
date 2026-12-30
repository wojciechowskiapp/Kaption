using System;
using System.Collections.Generic;
using System.Windows;

namespace GI_Subtitles.Services.Today
{
    // Wait past the loading screen before showing the card automatically once per game day.
    public sealed class FarmCardTrigger
    {
        public static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(8);

        private DateTime? _frontSinceUtc;

        // Skip process checks when no card can appear before reset.
        public static bool ShouldWatch(bool enabled, bool gameHasCard, string lastShownDay, string todayKey) =>
            enabled && gameHasCard && !string.Equals(lastShownDay, todayKey, StringComparison.Ordinal);

        /// <summary>Forgets when the game came to the front, so a skipped stretch never counts as settle time.</summary>
        public void Reset() => _frontSinceUtc = null;

        public bool Tick(bool enabled, bool gameInFront, string lastShownDay, string todayKey, DateTime nowUtc)
        {
            if (!gameInFront)
            {
                _frontSinceUtc = null;
                return false;
            }
            _frontSinceUtc ??= nowUtc;
            if (!enabled || string.Equals(lastShownDay, todayKey, StringComparison.Ordinal)) return false;
            return nowUtc - _frontSinceUtc.Value >= SettleTime;
        }
    }

    // Use physical pixels on the game monitor. Avoid dialogue and the stamina bar when possible.
    // Fall back to the top-right corner if every candidate overlaps.
    public static class FarmCardPlacement
    {
        public const double Margin = 24;

        public static Point Compute(Rect workArea, Size card, IReadOnlyList<Rect> avoid)
        {
            double right = workArea.Right - card.Width - Margin, left = workArea.Left + Margin;
            double top = workArea.Top + Margin, bottom = workArea.Bottom - card.Height - Margin;
            var spots = new List<Point> { new(right, top) };
            foreach (var r in avoid ?? Array.Empty<Rect>())
                if (!r.IsEmpty && r.Top < workArea.Top + workArea.Height * 0.25) spots.Add(new Point(right, r.Bottom + Margin));
            spots.Add(new Point(left, top));
            spots.Add(new Point(right, Math.Max(top, workArea.Top + workArea.Height * 0.25)));
            foreach (var r in avoid ?? Array.Empty<Rect>())
                if (!r.IsEmpty) spots.Add(new Point(right, Math.Max(workArea.Top, r.Top - card.Height - Margin)));
            spots.Add(new Point(right, bottom));
            foreach (var p in spots)
            {
                var box = new Rect(Clamp(p.X, workArea.Left, workArea.Right - card.Width), Clamp(p.Y, workArea.Top, workArea.Bottom - card.Height), card.Width, card.Height);
                if (!Overlaps(box, avoid)) return box.TopLeft;
            }
            return new Point(Clamp(right, workArea.Left, workArea.Right - card.Width), Clamp(top, workArea.Top, workArea.Bottom - card.Height));
        }

        private static bool Overlaps(Rect box, IReadOnlyList<Rect> avoid)
        {
            foreach (var r in avoid ?? Array.Empty<Rect>())
                if (!r.IsEmpty && box.IntersectsWith(r) && Rect.Intersect(box, r) is { Width: > 0.5, Height: > 0.5 }) return true;
            return false;
        }

        private static double Clamp(double v, double min, double max) => max < min ? min : Math.Min(Math.Max(v, min), max);
    }
}
