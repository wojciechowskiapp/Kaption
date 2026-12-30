using System;
using System.Globalization;
using System.Windows;

namespace GI_Subtitles.Services.Validation
{
    /// <summary>
    /// Masking prevents OCR from reading its own translation, but even a few blacked-out pixels can corrupt game text.
    /// Warn about any positive overlap so players can adjust the layout.
    /// </summary>
    public static class OverlayRegionValidator
    {
        // Before the first render, use the height cap as a conservative bound
        // because font size and line count are unknown.
        private const double ProjectionDefaultMaxHeightFraction = 0.25;

        // Keep the fallback width consistent with MainWindow.
        private const int DefaultMaxOverlayWidth = 900;

        // The -140 fallback applies to accent games.
        // Config-based projection uses each game's own pad.
        private const int DefaultPadVertical = -140;

        /// <summary>
        /// Region CSV stores x,y,w,h in physical screen pixels.
        /// Malformed regions count as unconfigured.
        /// </summary>
        public static Rect ParseRegion(string[] csv)
        {
            if (csv == null || csv.Length < 4) return Rect.Empty;
            if (!int.TryParse(csv[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x)) return Rect.Empty;
            if (!int.TryParse(csv[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y)) return Rect.Empty;
            if (!int.TryParse(csv[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int w)) return Rect.Empty;
            if (!int.TryParse(csv[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)) return Rect.Empty;
            if (w <= 0 || h <= 0) return Rect.Empty;
            return new Rect(x, y, w, h);
        }

        // WPF Rect.Intersect mutates its receiver. Preserve the caller's rectangles.
        private static Rect Intersect(Rect a, Rect b)
        {
            if (a.IsEmpty || b.IsEmpty) return Rect.Empty;
            var copy = a;
            copy.Intersect(b);
            return copy.IsEmpty ? Rect.Empty : copy;
        }

        /// <summary>
        /// Show one warning at a time, prioritizing dialogue over the secondary region.
        /// </summary>
        public static OverlapCheckResult Check(
            Rect overlayRect,
            Rect dialogueRegion,
            Rect secondaryRegion,
            bool overlayIsProjected)
        {
            if (overlayRect.IsEmpty || overlayRect.Width <= 0 || overlayRect.Height <= 0)
                return OverlapCheckResult.Safe(overlayRect, overlayIsProjected);

            var probes = new[]
            {
                (kind: OverlapRegionKind.Dialogue, rect: dialogueRegion),
                (kind: OverlapRegionKind.Secondary, rect: secondaryRegion),
            };

            foreach (var probe in probes)
            {
                if (probe.rect.IsEmpty) continue;
                var inter = Intersect(overlayRect, probe.rect);
                if (!inter.IsEmpty && inter.Width > 0 && inter.Height > 0)
                {
                    return new OverlapCheckResult
                    {
                        HasOverlap = true,
                        Kind = probe.kind,
                        RegionRect = probe.rect,
                        OverlayRect = overlayRect,
                        IntersectionRect = inter,
                        OverlayWasProjected = overlayIsProjected,
                    };
                }
            }

            return OverlapCheckResult.Safe(overlayRect, overlayIsProjected);
        }

        public static OverlapCheckResult Check(
            Rect overlayRect,
            string[] dialogueRegionCsv,
            string[] secondaryRegionCsv,
            bool overlayIsProjected)
        {
            return Check(
                overlayRect,
                ParseRegion(dialogueRegionCsv),
                ParseRegion(secondaryRegionCsv),
                overlayIsProjected);
        }

        // Match DefaultSubtitleLayoutEngine geometry without measuring text. WPF measurement of 400 characters
        // can stall a drag running at about 60 Hz.
        private const double EngineExtraWidthPadding = 200;

        /// <summary>
        /// Input and output bounds use physical screen pixels.
        /// Convert to WPF units for layout and configured limits.
        /// </summary>
        public static Rect ProjectOverlayRect(
            Rect captureRegionScreenPx,
            Rect screenBoundsScreenPx,
            double dpiScale,
            int maxOverlayHeightPx,
            int maxOverlayWidthPx,
            int padVertical,
            int padHorizontal)
        {
            if (captureRegionScreenPx.IsEmpty || dpiScale <= 0 || screenBoundsScreenPx.IsEmpty)
                return Rect.Empty;

            double scale = dpiScale;

            double regionLogicalY = captureRegionScreenPx.Y / scale;
            double regionLogicalW = captureRegionScreenPx.Width / scale;

            double screenTopLogical = screenBoundsScreenPx.Y / scale;
            double screenBottomLogical = (screenBoundsScreenPx.Y + screenBoundsScreenPx.Height) / scale;
            double screenLeftLogical = screenBoundsScreenPx.X / scale;
            double screenWidthLogical = screenBoundsScreenPx.Width / scale;
            double screenHeightLogical = screenBoundsScreenPx.Height / scale;

            double overlayWidthLogical = regionLogicalW + EngineExtraWidthPadding;

            // Auto height must use the same 25% screen cap as the renderer.
            double maxHeightLogical = maxOverlayHeightPx > 0
                ? maxOverlayHeightPx
                : screenHeightLogical * ProjectionDefaultMaxHeightFraction;

            double topLogical = regionLogicalY + padVertical;
            if (topLogical + maxHeightLogical > screenBottomLogical)
                topLogical = screenBottomLogical - maxHeightLogical;
            if (topLogical < screenTopLogical)
                topLogical = screenTopLogical;

            double leftLogical = screenLeftLogical + (screenWidthLogical - overlayWidthLogical) / 2 + padHorizontal;

            // MaxWidth limits text inside the panel.
            // Start with the padded outer width before applying a smaller cap.
            if (maxOverlayWidthPx > 0 && maxOverlayWidthPx < overlayWidthLogical)
                overlayWidthLogical = maxOverlayWidthPx;

            return new Rect(
                leftLogical * scale,
                topLogical * scale,
                overlayWidthLogical * scale,
                maxHeightLogical * scale);
        }

        public static Rect ProjectOverlayRectUsingConfig(
            Rect captureRegionScreenPx,
            Rect screenBoundsScreenPx,
            double dpiScale)
        {
            int maxH = Core.Config.Config.Get<int>("MaxOverlayHeight", 0);
            int maxW = Core.Config.Config.Get<int>("MaxOverlayWidth", DefaultMaxOverlayWidth);
            // Use the renderer's per-game offset or the warning can
            // miss real overlaps and flag safe frames.
            int padV = Core.Config.Config.GetPad(
                Services.Detection.GameRegionProfile.ForCurrentGame().SubtitlePadVertical);
            int padH = Core.Config.Config.GetPadHorizontal(0);
            return ProjectOverlayRect(
                captureRegionScreenPx, screenBoundsScreenPx, dpiScale,
                maxH, maxW, padV, padH);
        }
    }
}
