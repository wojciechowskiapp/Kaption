using System;
using System.Collections.Generic;
using System.Windows;
using GI_Subtitles.Models;

namespace GI_Subtitles.Services.Rendering
{
    public class SubtitleLayoutParams
    {
        public string Text { get; set; }

        public string Header { get; set; }

        /// <summary>Requested font size in pixels.</summary>
        public double FontSize { get; set; }

        /// <summary>Capture region in screen pixels: [x, y, width, height].</summary>
        public int[] CaptureRegion { get; set; }

        /// <summary>DPI scale factor (e.g. 1.0 for 96 DPI, 1.5 for 144 DPI).</summary>
        public double Scale { get; set; }

        public int PadVertical { get; set; }

        public int PadHorizontal { get; set; }

        // Available space between dialogue and the screen edge limits
        // automatic height. Null means unknown.
        public double? RoomForPanel { get; set; }

        /// <summary>Target screen bounds in WPF logical pixels.</summary>
        public Rect ScreenBounds { get; set; }

        /// <summary>Maximum allowed overlay height in logical pixels (0 = auto-calculate).</summary>
        public double MaxHeight { get; set; }

        /// <summary>Maximum allowed text width in logical pixels (0 = auto-calculate from region).</summary>
        public double MaxWidth { get; set; }

        public bool AutoShrinkText { get; set; } = true;

        public double MinFontSize { get; set; } = 12.0;

        public double StrokeThickness { get; set; } = 2.0;

        /// <summary>Pixels per DIP for text measurement.</summary>
        public double PixelsPerDip { get; set; } = 1.0;

        // Measure the real panel including padding, font and line balancing for auto-shrink.
        // Without a control the renderer estimates with Segoe UI.
        public Func<double, double, SubtitleContentMeasure> MeasureContent { get; set; }

        /// <summary>With auto-shrink on, the text shrinks until it fits in this many lines (0 = no limit).</summary>
        public int PreferredMaxLines { get; set; }
    }

    public readonly record struct SubtitleContentMeasure(Size Size, int Lines);

    // Window position and dimensions use WPF logical pixels.
    public class SubtitleLayoutResult
    {
        public double Left { get; set; }

        public double Top { get; set; }

        public double Width { get; set; }

        public double Height { get; set; }

        public double EffectiveFontSize { get; set; }

        public bool TextClipped { get; set; }

        public double EffectiveMaxTextWidth { get; set; }
    }

    public interface ISubtitleLayoutEngine
    {
        SubtitleLayoutResult CalculateLayout(SubtitleLayoutParams parameters);
    }
}
