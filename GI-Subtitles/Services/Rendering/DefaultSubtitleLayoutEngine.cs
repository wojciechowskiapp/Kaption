using System;
using System.Windows;
using System.Windows.Media;

namespace GI_Subtitles.Services.Rendering
{
    // Keep subtitles clear of dialogue and response options as the panel grows.
    public class DefaultSubtitleLayoutEngine : ISubtitleLayoutEngine
    {
        // Overlay border padding (must match MainWindow.xaml Border Padding="16,8,16,12")
        private const double PaddingHorizontal = 32; // 16 left + 16 right
        private const double PaddingVertical = 20;   // 8 top + 12 bottom
        private const double WindowMargin = 10;
        private const double ExtraWidthPadding = 200;

        public const double DefaultMaxHeightScreenFraction = 0.25;

        // Allow extra height in automatic mode to avoid cutting off the end of a sentence.
        public const double LongTextScreenFraction = 0.45;

        // Allow for the name, padding and window margin in addition to the text.
        private const double OneLineExtra = 50;

        public SubtitleLayoutResult CalculateLayout(SubtitleLayoutParams p)
        {
            if (p.CaptureRegion == null || p.CaptureRegion.Length < 4)
                return CreateFallbackResult(p);

            double scale = p.Scale > 0 ? p.Scale : 1.0;

            // Convert physical screen pixels to WPF logical pixels.
            double regionX = p.CaptureRegion[0] / scale;
            double regionY = p.CaptureRegion[1] / scale;
            double regionW = p.CaptureRegion[2] / scale;

            double overlayWidth = regionW + ExtraWidthPadding;
            double windowTextWidth = overlayWidth - PaddingHorizontal;
            double maxTextWidth = p.MaxWidth > 0 ? Math.Min(p.MaxWidth, windowTextWidth) : windowTextWidth;

            double maxHeight = p.MaxHeight;
            if (maxHeight <= 0)
            {
                // Past the free room the screen's edge would push the panel over the dialogue, and reading would stop.
                maxHeight = Math.Min(p.ScreenBounds.Height * DefaultMaxHeightScreenFraction, p.RoomForPanel ?? double.MaxValue);
            }

            double fontSize = p.FontSize > 0 ? p.FontSize : 16;
            double minFontSize = p.MinFontSize > 0 ? p.MinFontSize : 12;
            bool textClipped = false;

            var first = Measure(p, fontSize, maxTextWidth);
            double contentHeight = first.Height;
            int maxLines = p.PreferredMaxLines;
            bool TooLong(int lines) => maxLines > 0 && lines > maxLines;

            // Respect an explicit height. Automatic height can use the available room before clipping.
            // Keep at least one line visible so the overlap warning can guide the player.
            double Cut(double needed)
            {
                double longText = Math.Min(p.ScreenBounds.Height * LongTextScreenFraction, p.RoomForPanel ?? double.MaxValue);
                double limit = p.MaxHeight > 0 ? maxHeight : Math.Max(longText, fontSize + OneLineExtra);
                textClipped = needed > limit;
                return Math.Min(needed, limit);
            }

            if ((contentHeight > maxHeight || TooLong(first.Lines)) && p.AutoShrinkText)
            {
                // Try smaller sizes in one-pixel steps. Sacrifice at most 20% for fewer lines, then prioritize height.
                // Never truncate text just to save a line.
                double linesFloor = Math.Max(minFontSize, Math.Floor(fontSize * 0.8));
                double? best = null, heightOnly = null;
                double bestHeight = 0, heightOnlyHeight = 0;
                if (first.Height <= maxHeight) { heightOnly = fontSize; heightOnlyHeight = first.Height; }
                for (double tryFontSize = fontSize - 1; tryFontSize >= minFontSize; tryFontSize -= 1)
                {
                    if (heightOnly.HasValue && tryFontSize < linesFloor) break;
                    var m = Measure(p, tryFontSize, maxTextWidth);
                    if (m.Height > maxHeight) continue;
                    if (!heightOnly.HasValue) { heightOnly = tryFontSize; heightOnlyHeight = m.Height; }
                    if (tryFontSize >= linesFloor && !TooLong(m.Lines)) { best = tryFontSize; bestHeight = m.Height; break; }
                    if (!TooLong(first.Lines)) break;
                }

                if (best.HasValue) { fontSize = best.Value; contentHeight = bestHeight; }
                else if (heightOnly.HasValue) { fontSize = heightOnly.Value; contentHeight = heightOnlyHeight; }
                else
                {
                    fontSize = minFontSize;
                    contentHeight = Cut(Measure(p, minFontSize, maxTextWidth).Height);
                }
            }
            else if (contentHeight > maxHeight)
            {
                contentHeight = Cut(contentHeight);
            }

            double baseTop = regionY + p.PadVertical;

            double screenLeft = p.ScreenBounds.Left;
            double screenWidth = p.ScreenBounds.Width;
            double left = screenLeft + (screenWidth - overlayWidth) / 2 + p.PadHorizontal;

            double screenTop = p.ScreenBounds.Top;
            double screenBottom = p.ScreenBounds.Bottom;

            double top = baseTop;
            if (top + contentHeight > screenBottom)
            {
                top = screenBottom - contentHeight;
            }
            if (top < screenTop)
            {
                top = screenTop;
            }

            return new SubtitleLayoutResult
            {
                Left = left,
                Top = top,
                Width = overlayWidth,
                Height = contentHeight,
                EffectiveFontSize = fontSize,
                TextClipped = textClipped,
                EffectiveMaxTextWidth = maxTextWidth
            };
        }

        private (double Height, int Lines) Measure(SubtitleLayoutParams p, double fontSize, double maxTextWidth)
        {
            if (p.MeasureContent != null)
            {
                var m = p.MeasureContent(fontSize, maxTextWidth);
                return (m.Size.Height + WindowMargin, m.Lines);
            }
            var textSize = MeasureFullContent(p.Text, p.Header, fontSize, maxTextWidth, p.StrokeThickness, p.PixelsPerDip);
            return (textSize.Height + PaddingVertical + WindowMargin, 0);
        }

        private Size MeasureFullContent(string text, string header, double fontSize, double maxWidth, double strokeThickness, double pixelsPerDip)
        {
            if (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(header))
                return new Size(0, fontSize + strokeThickness * 2);

            var fontFamily = new FontFamily("Segoe UI");
            double totalHeight = 0;
            double maxContentWidth = 0;

            if (!string.IsNullOrEmpty(header))
            {
                double headerFontSize = Math.Max(fontSize - 2, 10);
                var headerSize = OutlinedTextBlock.MeasureText(
                    header, headerFontSize, fontFamily, FontWeights.Bold,
                    FontStyles.Normal, maxWidth, strokeThickness, pixelsPerDip);
                totalHeight += headerSize.Height + 4; // 4px margin below header
                maxContentWidth = Math.Max(maxContentWidth, headerSize.Width);
            }

            if (!string.IsNullOrEmpty(text))
            {
                var textSize = OutlinedTextBlock.MeasureText(
                    text, fontSize, fontFamily, FontWeights.Bold,
                    FontStyles.Normal, maxWidth, strokeThickness, pixelsPerDip);
                totalHeight += textSize.Height;
                maxContentWidth = Math.Max(maxContentWidth, textSize.Width);
            }

            return new Size(maxContentWidth, totalHeight);
        }

        private SubtitleLayoutResult CreateFallbackResult(SubtitleLayoutParams p)
        {
            return new SubtitleLayoutResult
            {
                Left = 100,
                Top = 100,
                Width = 600,
                Height = 80,
                EffectiveFontSize = p.FontSize > 0 ? p.FontSize : 16,
                TextClipped = false,
                EffectiveMaxTextWidth = 550
            };
        }
    }
}
