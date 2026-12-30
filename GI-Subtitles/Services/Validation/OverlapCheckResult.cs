using System.Windows;

namespace GI_Subtitles.Services.Validation
{
    public enum OverlapRegionKind
    {
        None,
        Dialogue,   // primary OCR region (Config["Region"])
        Secondary,  // optional secondary region (Config["Region2"])
    }

    /// <summary>
    /// Use physical screen pixels like the stored region CSV. Divide by the DPI scale only when drawing in WPF
    /// to avoid rounding the intersection twice.
    /// </summary>
    public class OverlapCheckResult
    {
        public bool HasOverlap { get; set; }

        /// <summary>Report the dialogue region first when both overlap.</summary>
        public OverlapRegionKind Kind { get; set; }

        public Rect RegionRect { get; set; }

        public Rect OverlayRect { get; set; }

        public Rect IntersectionRect { get; set; }

        /// <summary>
        /// Estimated bounds come from layout projection before a live overlay is available.
        /// </summary>
        public bool OverlayWasProjected { get; set; }

        public static OverlapCheckResult Safe(Rect overlayRect, bool projected)
            => new OverlapCheckResult
            {
                HasOverlap = false,
                Kind = OverlapRegionKind.None,
                RegionRect = Rect.Empty,
                OverlayRect = overlayRect,
                IntersectionRect = Rect.Empty,
                OverlayWasProjected = projected,
            };
    }
}
