using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using GI_Subtitles.Models;
using OpenCvSharp;
using PaddleOCRSharp;

namespace GI_Subtitles.Services.OCR.Classification
{
    /// <summary>
    /// Genshin and Star Rail use gold or cyan names above white dialogue. Comparing box edges missed the speaker
    /// in 29% of one Genshin recording, so compare row centres.
    /// </summary>
    public sealed class AccentColorTextBlockClassifier : ITextBlockClassifier
    {
        /// <summary>Stateless and safe to share across threads.</summary>
        public static readonly AccentColorTextBlockClassifier Instance =
            new AccentColorTextBlockClassifier(filterJunk: false, dropSideRows: false);

        public static readonly AccentColorTextBlockClassifier WithJunkFilter =
            new AccentColorTextBlockClassifier(filterJunk: true, dropSideRows: false);

        /// <summary>
        /// Star Rail's right-hand prompts, choices and phone panel can enter the dialogue crop.
        /// </summary>
        public static readonly AccentColorTextBlockClassifier WithJunkAndSideRowFilter =
            new AccentColorTextBlockClassifier(filterJunk: true, dropSideRows: true);

        private static readonly AccentColorTextBlockClassifier WithSideRowFilter =
            new AccentColorTextBlockClassifier(filterJunk: false, dropSideRows: true);

        private const float AccentRatio = 0.20f;

        private const float WholeRowAccentRatio = 0.70f;

        // Bright scenery washes out both rows. Genshin titles retain 0.62–1.0 of the name's accent share,
        // compared with 0.20–0.63 for a first row with a highlighted word.
        private const float TitleAccentShare = 0.65f;

        // Measured name height was 1.26 times the stray glyph above it.
        private const float StrayGlyphHeightRatio = 1.2f;

        private readonly bool _filterJunk;
        private readonly bool _dropSideRows;

        private AccentColorTextBlockClassifier(bool filterJunk, bool dropSideRows)
        {
            _filterJunk = filterJunk;
            _dropSideRows = dropSideRows;
        }

        public static AccentColorTextBlockClassifier For(bool filterJunk, bool dropSideRows) => (filterJunk, dropSideRows) switch
        {
            (false, false) => Instance,
            (true, false) => WithJunkFilter,
            (true, true) => WithJunkAndSideRowFilter,
            (false, true) => WithSideRowFilter,
        };

        public DetectedTextResult Classify(Mat colorFrame, List<TextBlock> textBlocks)
        {
            var result = new DetectedTextResult();

            if (textBlocks == null || textBlocks.Count == 0)
                return result;

            if (colorFrame == null || colorFrame.Empty())
            {
                foreach (var block in textBlocks)
                {
                    if (string.IsNullOrWhiteSpace(block.Text)) continue;
                    if (_filterJunk && OcrTextJunkFilter.IsJunk(block.Text)) continue;
                    result.DialogueBlocks.Add(OcrBlockGeometry.ToTextBlockInfo(block, isNpc: false));
                }
                return result;
            }

            using var hsvFrame = new Mat();
            Cv2.CvtColor(colorFrame, hsvFrame, ColorConversionCodes.BGR2HSV);

            var usable = new List<TextBlockInfo>(textBlocks.Count);
            foreach (var block in textBlocks)
            {
                if (block.BoxPoints == null || block.BoxPoints.Length < 4 || string.IsNullOrWhiteSpace(block.Text))
                    continue;
                if (_filterJunk && OcrTextJunkFilter.IsJunk(block.Text))
                    continue;
                usable.Add(OcrBlockGeometry.ToTextBlockInfo(block, isNpc: false));
            }

            // Remove junk first so stray glyphs cannot pull prompts left.
            // Exclude side rows before finding names and roles.
            if (_dropSideRows)
                usable = WithoutSideRows(usable, colorFrame.Width);

            var candidates = new List<(TextBlockInfo Info, bool IsNpcColor, float Accent)>(usable.Count);
            foreach (var info in usable)
            {
                float accent = AccentShare(hsvFrame, info.BoxPoints);
                bool isNpcColor = accent >= AccentRatio;
                info.IsNpcText = isNpcColor;
                candidates.Add((info, isNpcColor, accent));
            }

            // Keep lower highlights and HDR scenery from turning whole sentences into names.
            var coloured = candidates.Where(candidate => candidate.IsNpcColor)
                .OrderBy(candidate => candidate.Info.BoundingRect.Top).ToList();
            while (IsStrayGlyph(coloured, candidates))
            {
                TextBlockInfo stray = coloured[0].Info;
                coloured.RemoveAt(0);
                candidates.RemoveAll(candidate => ReferenceEquals(candidate.Info, stray));
            }
            var nonColoured = candidates.Where(candidate => !candidate.IsNpcColor).ToList();
            float npcBandBottom = float.MinValue;
            TextBlockInfo nameTop = null;
            float titleAccent = 0f;
            if (coloured.Count > 0)
            {
                var topmost = coloured[0];
                nameTop = topmost.Info;
                titleAccent = topmost.Accent * TitleAccentShare;
                float top = topmost.Info.BoundingRect.Top;
                float topLineHeight = Math.Max(1f, topmost.Info.BoundingRect.Height);

                // Genshin boxes are only 1–6 px apart, within detector jitter. An isolated name waits for typed dialogue
                // instead of matching as speech.
                bool isolatedNameOnly = candidates.Count == 1;
                bool separatedFromBody = false;
                if (nonColoured.Count > 0)
                {
                    separatedFromBody = nonColoured.All(candidate => !SharesRow(topmost.Info, candidate.Info));
                }
                else if (topmost.Accent >= WholeRowAccentRatio)
                {
                    // A fully coloured name may sit above partly highlighted speech.
                    // Keep ambiguous rows together.
                    separatedFromBody = coloured.Exists(candidate =>
                        candidate.Accent < titleAccent && !SharesRow(topmost.Info, candidate.Info));
                }

                if (isolatedNameOnly || separatedFromBody)
                    npcBandBottom = top + topLineHeight * 1.5f;
            }

            foreach (var candidate in candidates)
            {
                bool isNpc = candidate.IsNpcColor && candidate.Info.BoundingRect.Top <= npcBandBottom &&
                    (SharesRow(nameTop, candidate.Info) || IsTitleRow(candidate.Info, candidates, titleAccent));
                candidate.Info.IsNpcText = isNpc;
                if (isNpc)
                    result.NpcBlocks.Add(candidate.Info);
                else
                    result.DialogueBlocks.Add(candidate.Info);
            }

            // Several fully coloured blocks usually mean highlighted dialogue.
            if (result.DialogueBlocks.Count == 0 && result.NpcBlocks.Count > 1)
            {
                result.DialogueBlocks.AddRange(result.NpcBlocks);
                result.NpcBlocks.Clear();
            }

            // White or grey role labels between a name and its dialogue look
            // like speech but should stay untranslated.
            if (result.NpcBlocks.Count > 0 && result.DialogueBlocks.Count > 1)
            {
                ReclassifyRoleTextBlocks(result);
            }

            // The reader returns the pieces of one printed row in any order.
            result.NpcBlocks = InReadingOrder(result.NpcBlocks);
            result.DialogueBlocks = InReadingOrder(result.DialogueBlocks);
            return result;
        }

        private static List<TextBlockInfo> InReadingOrder(List<TextBlockInfo> blocks) =>
            blocks.Count < 2 ? blocks : GeometryTextBlockClassifier.GroupIntoRowBands(blocks).SelectMany(band => band).ToList();

        private static bool SharesRow(TextBlockInfo name, TextBlockInfo other) =>
            Math.Abs(OcrBlockGeometry.CentreY(other) - OcrBlockGeometry.CentreY(name))
                < Math.Max(2f, name.BoundingRect.Height * 0.5f);

        // A short glyph above taller accent text can come from the artwork.
        // A real single-character name like 魈 is tallest.
        private static bool IsStrayGlyph(List<(TextBlockInfo Info, bool IsNpcColor, float Accent)> coloured,
            List<(TextBlockInfo Info, bool IsNpcColor, float Accent)> candidates)
        {
            if (coloured.Count < 2 || coloured[0].Info.Text.Trim().Length != 1) return false;
            TextBlockInfo top = coloured[0].Info;
            return candidates.TrueForAll(other => ReferenceEquals(other.Info, top) || !SharesRow(top, other.Info)) &&
                   coloured.Exists(other => other.Info.Text.Trim().Length > 1 &&
                       other.Info.BoundingRect.Height >= top.BoundingRect.Height * StrayGlyphHeightRatio);
        }

        // A highlighted word alone does not make the entire row a name.
        private static bool IsTitleRow(TextBlockInfo block,
            List<(TextBlockInfo Info, bool IsNpcColor, float Accent)> candidates, float titleAccent) =>
            candidates.TrueForAll(other => other.Accent >= titleAccent || !SharesRow(block, other.Info));

        // Star Rail word gaps measure at most 0.8 row heights.
        // A choice beside a name measured 7.7 heights away.
        internal const float SideRowGapHeights = 2f;

        // Join word gaps before filtering.
        // Dialogue can split across the cutoff and a choice can share the name's row.
        private static List<TextBlockInfo> WithoutSideRows(List<TextBlockInfo> usable, int frameWidth)
        {
            float sideStart = SpeakerRowTextBlockClassifier.SideRowStartFraction * frameWidth;
            HashSet<TextBlockInfo> side = null;
            foreach (var band in GeometryTextBlockClassifier.GroupIntoRowBands(usable))
            {
                int start = 0;
                float right = band[0].BoundingRect.Right;
                for (int i = 1; i <= band.Count; i++)
                {
                    if (i < band.Count)
                    {
                        RectangleF prev = band[i - 1].BoundingRect, next = band[i].BoundingRect;
                        float gap = next.Left - right;
                        if (gap <= SideRowGapHeights * Math.Max(1f, Math.Min(prev.Height, next.Height)))
                        {
                            right = Math.Max(right, next.Right);
                            continue;
                        }
                    }
                    if (band[start].BoundingRect.Left >= sideStart)
                    {
                        side ??= new HashSet<TextBlockInfo>();
                        for (int j = start; j < i; j++) side.Add(band[j]);
                    }
                    if (i < band.Count)
                    {
                        start = i;
                        right = band[i].BoundingRect.Right;
                    }
                }
            }
            return side == null ? usable : usable.Where(info => !side.Contains(info)).ToList();
        }

        private static void ReclassifyRoleTextBlocks(DetectedTextResult result)
        {
            var sorted = result.DialogueBlocks
                .OrderBy(b => b.BoundingRect.Top + b.BoundingRect.Height / 2f)
                .ToList();

            if (sorted.Count < 2) return;

            float npcTop = float.MaxValue;
            float npcBottom = 0;
            float npcAvgHeight = 0;
            foreach (var npc in result.NpcBlocks)
            {
                if (npc.BoundingRect.Top < npcTop)
                    npcTop = npc.BoundingRect.Top;
                if (npc.BoundingRect.Bottom > npcBottom)
                    npcBottom = npc.BoundingRect.Bottom;
                npcAvgHeight += npc.BoundingRect.Height;
            }
            if (result.NpcBlocks.Count > 0)
                npcAvgHeight /= result.NpcBlocks.Count;

            float maxGap = 0;
            int gapIndex = -1;
            for (int i = 0; i < sorted.Count - 1; i++)
            {
                float gap = sorted[i + 1].BoundingRect.Top - sorted[i].BoundingRect.Bottom;
                if (gap > maxGap)
                {
                    maxGap = gap;
                    gapIndex = i;
                }
            }

            float medianDialogueHeight = sorted
                .Select(block => Math.Max(1f, block.BoundingRect.Height))
                .OrderBy(height => height)
                .ElementAt(sorted.Count / 2);

            // Resolution-relative gap: a fixed 15 px threshold wrongly
            // reclassified ordinary two-line dialogue at 4K.
            if (gapIndex < 0 || maxGap < Math.Max(8f, medianDialogueHeight * 0.65f)) return;

            var aboveGap = sorted.Take(gapIndex + 1).ToList();
            var belowGap = sorted.Skip(gapIndex + 1).ToList();

            int aboveTextLen = aboveGap.Sum(b => b.Text.Length);
            int belowTextLen = belowGap.Sum(b => b.Text.Length);
            if (aboveTextLen >= belowTextLen) return;

            // Short dialogue can have few characters. Role labels must also be visibly smaller.
            float aboveAvgHeight = aboveGap.Average(b => Math.Max(1f, b.BoundingRect.Height));
            float belowAvgHeight = belowGap.Average(b => Math.Max(1f, b.BoundingRect.Height));
            if (aboveAvgHeight > belowAvgHeight * 0.82f) return;

            // Options and banners above the name must stay in the match input.
            if (npcTop < float.MaxValue &&
                aboveGap.Any(block => OcrBlockGeometry.CentreY(block) <= npcTop)) return;

            // Scale proximity by name height with an 80 px minimum for low resolutions.
            float proximityThreshold = Math.Max(npcAvgHeight * 3f, 80f);
            float aboveCenterY = aboveGap.Average(b => b.BoundingRect.Top + b.BoundingRect.Height / 2f);
            if (npcBottom > 0 && (aboveCenterY - npcBottom) > proximityThreshold) return;

            foreach (var block in aboveGap)
            {
                block.IsNpcText = true;
                result.DialogueBlocks.Remove(block);
                result.NpcBlocks.Add(block);
            }
        }

        // Genshin cyan spans H=75–105, below the blue panel at 107–115.
        // Requiring 20% of bright pixels prevents background specks from reclassifying white text.
        internal static bool IsColoredTextBlock(Mat hsvFrame, PointF[] boxPoints)
            => AccentShare(hsvFrame, boxPoints) >= AccentRatio;

        private static float AccentShare(Mat hsvFrame, PointF[] boxPoints)
        {
            float minX = float.MaxValue, minY = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < 4; i++)
            {
                if (boxPoints[i].X < minX) minX = boxPoints[i].X;
                if (boxPoints[i].Y < minY) minY = boxPoints[i].Y;
                if (boxPoints[i].X > maxX) maxX = boxPoints[i].X;
                if (boxPoints[i].Y > maxY) maxY = boxPoints[i].Y;
            }

            int x1 = Math.Max(0, (int)minX);
            int y1 = Math.Max(0, (int)minY);
            int x2 = Math.Min(hsvFrame.Width - 1, (int)maxX);
            int y2 = Math.Min(hsvFrame.Height - 1, (int)maxY);

            if (x2 <= x1 || y2 <= y1)
                return 0f;

            var roi = new Rect(x1, y1, x2 - x1, y2 - y1);
            using var cropped = new Mat(hsvFrame, roi);

            var channels = Cv2.Split(cropped);
            try
            {
                var hChannel = channels[0];
                var sChannel = channels[1];
                var vChannel = channels[2];

                using var brightMask = new Mat();
                Cv2.Threshold(vChannel, brightMask, 180, 255, ThresholdTypes.Binary);

                int brightCount = Cv2.CountNonZero(brightMask);
                if (brightCount < 5)
                    return 0f;

                // Saturation alone also accepts bright HDR backgrounds.
                using var saturatedMask = new Mat();
                Cv2.Threshold(sChannel, saturatedMask, 45, 255, ThresholdTypes.Binary);
                using var goldHueMask = new Mat();
                Cv2.InRange(hChannel, new Scalar(8), new Scalar(45), goldHueMask);
                using var cyanHueMask = new Mat();
                Cv2.InRange(hChannel, new Scalar(75), new Scalar(105), cyanHueMask);
                using var accentHueMask = new Mat();
                Cv2.BitwiseOr(goldHueMask, cyanHueMask, accentHueMask);
                using var accentTextMask = new Mat();
                Cv2.BitwiseAnd(brightMask, saturatedMask, accentTextMask);
                Cv2.BitwiseAnd(accentTextMask, accentHueMask, accentTextMask);

                int accentCount = Cv2.CountNonZero(accentTextMask);
                return accentCount < 5 ? 0f : (float)accentCount / brightCount;
            }
            finally
            {
                foreach (var ch in channels) ch?.Dispose();
            }
        }
    }
}
