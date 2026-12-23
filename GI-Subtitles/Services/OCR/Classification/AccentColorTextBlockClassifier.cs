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
    /// Speaker/body split by accent colour — the shipping behaviour for Genshin
    /// Impact and Honkai: Star Rail, moved here verbatim from
    /// <c>ImageProcessor.ClassifyTextBlocksWithPositions</c> when the
    /// <see cref="ITextBlockClassifier"/> seam was introduced for Zenless Zone Zero.
    ///
    /// <para>A block is a speaker name when at least 20% of its bright
    /// (V &gt; 180) pixels are saturated (S &gt; 45) <em>and</em> sit in the gold
    /// band (H 8–45) or the light-cyan band (H 75–105) of the 7.0 dialogue UI.
    /// Both games' dialogue bodies are white, so their saturation is near zero
    /// and they never trip the gate.</para>
    ///
    /// <para>The hue/saturation thresholds, the band-bottom rule, the all-accent
    /// fallback and the role-text reclassification came across from
    /// <c>ImageProcessor</c> unchanged. Two rules were revised since. The
    /// name-versus-highlight separation test compared box edges and so
    /// dropped the speaker on 29% of a recorded Genshin scene; it now compares
    /// row centres. A row under the name joins it only when it is accent
    /// about as much as the name is (<see cref="TitleAccentShare"/>). The <c>NpcClassifier_*</c> tests in
    /// <c>RuntimeRegressionTests</c> pin both behaviours and still call through
    /// <c>ImageProcessor</c>'s shim.</para>
    /// </summary>
    public sealed class AccentColorTextBlockClassifier : ITextBlockClassifier
    {
        /// <summary>Shared stateless instance — safe to reuse across threads.</summary>
        public static readonly AccentColorTextBlockClassifier Instance =
            new AccentColorTextBlockClassifier(filterJunk: false, dropSideRows: false);

        /// <summary>
        /// The same split after dropping <see cref="OcrTextJunkFilter"/> blocks (HUD readouts, watermarks, single
        /// glyphs), for a profile with <c>FiltersOcrJunk</c>. A frame of nothing but junk has no dialogue.
        /// </summary>
        public static readonly AccentColorTextBlockClassifier WithJunkFilter =
            new AccentColorTextBlockClassifier(filterJunk: true, dropSideRows: false);

        /// <summary>
        /// The junk-filtering split that also drops side rows (profile <c>DropsSideRows</c>, Star Rail): a row whose
        /// left edge lies right of <see cref="SpeakerRowTextBlockClassifier.SideRowStartFraction"/> of the frame is a
        /// HUD prompt, a choice option or the phone panel, never the centred dialogue.
        /// </summary>
        public static readonly AccentColorTextBlockClassifier WithJunkAndSideRowFilter =
            new AccentColorTextBlockClassifier(filterJunk: true, dropSideRows: true);

        private static readonly AccentColorTextBlockClassifier WithSideRowFilter =
            new AccentColorTextBlockClassifier(filterJunk: false, dropSideRows: true);

        /// <summary>Accent share of a block's bright pixels from which it counts as coloured.</summary>
        private const float AccentRatio = 0.20f;

        /// <summary>The share from which the topmost row is accent all through.</summary>
        private const float WholeRowAccentRatio = 0.70f;

        /// <summary>
        /// How much of the name's own accent share a row under it needs to be part of the name (a title). Relative,
        /// because bright scenery washes both out. Measured on Genshin: a title keeps 0.62-1.0 of the name's share, the
        /// first row of a line with a highlighted word 0.20-0.63.
        /// </summary>
        private const float TitleAccentShare = 0.65f;

        /// <summary>A name row is at least this much taller than a glyph read off the art above it (measured: 1.26).</summary>
        private const float StrayGlyphHeightRatio = 1.2f;

        private readonly bool _filterJunk;
        private readonly bool _dropSideRows;

        private AccentColorTextBlockClassifier(bool filterJunk, bool dropSideRows)
        {
            _filterJunk = filterJunk;
            _dropSideRows = dropSideRows;
        }

        /// <summary>The shared instance for a profile's <c>FiltersOcrJunk</c> and <c>DropsSideRows</c>.</summary>
        public static AccentColorTextBlockClassifier For(bool filterJunk, bool dropSideRows) => (filterJunk, dropSideRows) switch
        {
            (false, false) => Instance,
            (true, false) => WithJunkFilter,
            (true, true) => WithJunkAndSideRowFilter,
            (false, true) => WithSideRowFilter,
        };

        /// <inheritdoc/>
        public DetectedTextResult Classify(Mat colorFrame, List<TextBlock> textBlocks)
        {
            var result = new DetectedTextResult();

            if (textBlocks == null || textBlocks.Count == 0)
                return result;

            // If no color frame, treat all as dialogue (preserve positions)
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

            // After the junk filter, so a stray glyph cannot pull a prompt's row left; before the colour gate, so the
            // name band and the role-text rule never see a side row.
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

            // NPC names occupy the first accent-coloured line above the body.
            // Genshin 7.0 also uses a light cyan name style. A highlighted word
            // or a coloured/HDR background lower in the crop
            // must remain dialogue instead of deleting most of the sentence.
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

                // A speaker name is a gold/cyan line on its own row; accent
                // highlighting *inside* a dialogue line must stay in the body.
                // Row occupancy answers that, where the gap between the two boxes
                // does not: Genshin's name and first body line leave 1–6 px
                // between their detected boxes, so a gap threshold is decided by
                // detector jitter, and any block above the name — a choice-menu
                // option, a glyph hallucinated on the character art — is not the
                // body being tested for. A lone accent line is kept as NPC-only so
                // the bounded OCR retry can wait for typewriter text instead of
                // matching a name as if it were dialogue.
                bool isolatedNameOnly = candidates.Count == 1;
                bool separatedFromBody = false;
                if (nonColoured.Count > 0)
                {
                    separatedFromBody = nonColoured.All(candidate => !SharesRow(topmost.Info, candidate.Info));
                }
                else if (topmost.Accent >= WholeRowAccentRatio)
                {
                    // Every row passed the gate. A name accent all through, over rows that are only partly so, is a
                    // name above a line with highlighted words; anything less certain stays one text.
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

            // Multiple all-accent blocks are more likely highlighted dialogue.
            // Keep a single isolated top line as NPC-only (see above).
            if (result.DialogueBlocks.Count == 0 && result.NpcBlocks.Count > 1)
            {
                result.DialogueBlocks.AddRange(result.NpcBlocks);
                result.NpcBlocks.Clear();
            }

            // NPC role text detection: when NPC name (gold) is present and there are
            // multiple dialogue blocks, detect role text (e.g. "Owner, With Wind Comes Glory")
            // positioned between the NPC name and actual dialogue. Role text is white/grey
            // so the color classifier treats it as dialogue, but it shouldn't be translated.
            if (result.NpcBlocks.Count > 0 && result.DialogueBlocks.Count > 1)
            {
                ReclassifyRoleTextBlocks(result);
            }

            // The reader returns the pieces of one printed row in any order.
            result.NpcBlocks = InReadingOrder(result.NpcBlocks);
            result.DialogueBlocks = InReadingOrder(result.DialogueBlocks);
            return result;
        }

        /// <summary>Top to bottom, and left to right within a printed row.</summary>
        private static List<TextBlockInfo> InReadingOrder(List<TextBlockInfo> blocks) =>
            blocks.Count < 2 ? blocks : GeometryTextBlockClassifier.GroupIntoRowBands(blocks).SelectMany(band => band).ToList();

        /// <summary>The block's centre lies within half the name's height of the name's own.</summary>
        private static bool SharesRow(TextBlockInfo name, TextBlockInfo other) =>
            Math.Abs(OcrBlockGeometry.CentreY(other) - OcrBlockGeometry.CentreY(name))
                < Math.Max(2f, name.BoundingRect.Height * 0.5f);

        /// <summary>
        /// The topmost accent block is a single character on a row of its own, above longer and taller accent text: a
        /// glyph read off the art, not the speaker. A one-character name (魈) is the tallest text there itself.
        /// </summary>
        private static bool IsStrayGlyph(List<(TextBlockInfo Info, bool IsNpcColor, float Accent)> coloured,
            List<(TextBlockInfo Info, bool IsNpcColor, float Accent)> candidates)
        {
            if (coloured.Count < 2 || coloured[0].Info.Text.Trim().Length != 1) return false;
            TextBlockInfo top = coloured[0].Info;
            return candidates.TrueForAll(other => ReferenceEquals(other.Info, top) || !SharesRow(top, other.Info)) &&
                   coloured.Exists(other => other.Info.Text.Trim().Length > 1 &&
                       other.Info.BoundingRect.Height >= top.BoundingRect.Height * StrayGlyphHeightRatio);
        }

        /// <summary>Accent enough, and so is everything beside it: a highlighted word read as a block of its own is not.</summary>
        private static bool IsTitleRow(TextBlockInfo block,
            List<(TextBlockInfo Info, bool IsNpcColor, float Accent)> candidates, float titleAccent) =>
            candidates.TrueForAll(other => other.Accent >= titleAccent || !SharesRow(block, other.Info));

        /// <summary>
        /// Blocks of one row band further apart than this many block heights are separate pieces of the screen. Star
        /// Rail, measured: pieces of one dialogue row sit at most 0.8 of a height apart (word spaces); a choice option
        /// that shares the speaker's band sits 7.7 heights right of the name.
        /// </summary>
        internal const float SideRowGapHeights = 2f;

        /// <summary>
        /// Drops every piece of a row (blocks at one height, joined across word gaps) whose left edge lies right of the
        /// side-row line. Pieces, not blocks: the reader can split a long dialogue row, and its right part starts past
        /// the line. Pieces, not whole bands: a choice option can share the speaker's band. OCR order is kept.
        /// </summary>
        private static List<TextBlockInfo> WithoutSideRows(List<TextBlockInfo> usable, int frameWidth)
        {
            float sideStart = SpeakerRowTextBlockClassifier.SideRowStartFraction * frameWidth;
            HashSet<TextBlockInfo> side = null;
            foreach (var band in GeometryTextBlockClassifier.GroupIntoRowBands(usable))
            {
                // A band of several blocks comes back sorted by left edge.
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

        /// <summary>
        /// Reclassify NPC role text blocks (e.g. "Owner, With Wind Comes Glory") from dialogue to NPC.
        ///
        /// In Genshin Impact, the dialogue area layout is:
        ///   NPC Name (gold)  ← already classified as NPC by color
        ///   Role Text (white/grey, smaller font, between decorative lines)  ← sometimes absent
        ///   Dialogue (white, larger font)
        ///
        /// Called only when NPC name (gold) was detected AND there are 2+ dialogue blocks.
        /// Strategy: sort dialogue blocks by Y, find the largest vertical gap.
        /// Blocks above the gap with shorter text that are near the NPC name → role text.
        ///
        /// Edge cases handled:
        /// - No role text: gap between dialogue blocks is small → early return, no reclassification
        /// - Multi-line dialogue: OCR blocks are close together (small gap) → not reclassified
        /// - Cutscene (no NPC name): caller guards with NpcBlocks.Count > 0 check
        /// - Different resolutions: proximity threshold scales with NPC block height
        /// </summary>
        private static void ReclassifyRoleTextBlocks(DetectedTextResult result)
        {
            var sorted = result.DialogueBlocks
                .OrderBy(b => b.BoundingRect.Top + b.BoundingRect.Height / 2f)
                .ToList();

            if (sorted.Count < 2) return;

            // Compute NPC name edges and average height (for resolution-relative thresholds)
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

            // Find the largest Y gap between consecutive dialogue blocks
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

            // Role text is always shorter than dialogue
            int aboveTextLen = aboveGap.Sum(b => b.Text.Length);
            int belowTextLen = belowGap.Sum(b => b.Text.Length);
            if (aboveTextLen >= belowTextLen) return;

            // Role text is visibly smaller than dialogue. Character count alone
            // is not evidence: a short first dialogue line is still dialogue.
            float aboveAvgHeight = aboveGap.Average(b => Math.Max(1f, b.BoundingRect.Height));
            float belowAvgHeight = belowGap.Average(b => Math.Max(1f, b.BoundingRect.Height));
            if (aboveAvgHeight > belowAvgHeight * 0.82f) return;

            // Role text is printed between the speaker and the dialogue, so a
            // block above the speaker is some other on-screen element — a choice
            // option, a quest banner. Folding one of those into the name deletes
            // it from the match input, which is worse than leaving it in the body.
            if (npcTop < float.MaxValue &&
                aboveGap.Any(block => OcrBlockGeometry.CentreY(block) <= npcTop)) return;

            // Above-gap blocks must be near the NPC name (scales with resolution:
            // 3x NPC name height, minimum 80px to handle low-res captures)
            float proximityThreshold = Math.Max(npcAvgHeight * 3f, 80f);
            float aboveCenterY = aboveGap.Average(b => b.BoundingRect.Top + b.BoundingRect.Height / 2f);
            if (npcBottom > 0 && (aboveCenterY - npcBottom) > proximityThreshold) return;

            // All checks passed — reclassify above-gap blocks as NPC role text
            foreach (var block in aboveGap)
            {
                block.IsNpcText = true;
                result.DialogueBlocks.Remove(block);
                result.NpcBlocks.Add(block);
            }
        }

        /// <summary>
        /// Detect speaker-name accent pixels. Genshin uses gold/amber in the
        /// classic dialogue UI and light cyan in the 7.0 blue dialogue UI.
        /// Restricting cyan to H=75..105 deliberately excludes the deeper blue
        /// panel/background (normally H≈107..115), while the 20% bright-pixel
        /// ratio prevents a few background pixels from reclassifying white body.
        ///
        /// <para>Internal rather than private so the legacy
        /// <c>ImageProcessor.ClassifyTextBlocks</c> overload — dead in the runtime
        /// path but still compiled — can keep calling the one implementation
        /// instead of carrying a copy that could drift.</para>
        /// </summary>
        internal static bool IsColoredTextBlock(Mat hsvFrame, PointF[] boxPoints)
            => AccentShare(hsvFrame, boxPoints) >= AccentRatio;

        /// <summary>The accent share of the block's bright pixels, 0 to 1; 0 when there is too little to judge.</summary>
        private static float AccentShare(Mat hsvFrame, PointF[] boxPoints)
        {
            // Compute axis-aligned bounding rect from the 4 corners
            float minX = float.MaxValue, minY = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < 4; i++)
            {
                if (boxPoints[i].X < minX) minX = boxPoints[i].X;
                if (boxPoints[i].Y < minY) minY = boxPoints[i].Y;
                if (boxPoints[i].X > maxX) maxX = boxPoints[i].X;
                if (boxPoints[i].Y > maxY) maxY = boxPoints[i].Y;
            }

            // Clamp to frame bounds
            int x1 = Math.Max(0, (int)minX);
            int y1 = Math.Max(0, (int)minY);
            int x2 = Math.Min(hsvFrame.Width - 1, (int)maxX);
            int y2 = Math.Min(hsvFrame.Height - 1, (int)maxY);

            if (x2 <= x1 || y2 <= y1)
                return 0f;

            // Crop the bounding rect from the HSV frame
            var roi = new Rect(x1, y1, x2 - x1, y2 - y1);
            using var cropped = new Mat(hsvFrame, roi);

            // Split into H, S, V channels
            var channels = Cv2.Split(cropped);
            try
            {
                var hChannel = channels[0];
                var sChannel = channels[1];
                var vChannel = channels[2];

                // Mask: only bright pixels (V > 180) — these are the actual text pixels
                using var brightMask = new Mat();
                Cv2.Threshold(vChannel, brightMask, 180, 255, ThresholdTypes.Binary);

                int brightCount = Cv2.CountNonZero(brightMask);
                if (brightCount < 5)
                    return 0f; // Not enough bright pixels to classify

                // NPC names use a gold/amber or light-cyan hue. Saturation alone classified
                // any bright HDR/coloured background as an NPC name and could
                // discard most dialogue blocks.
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
                // Dispose all channel Mats
                foreach (var ch in channels) ch?.Dispose();
            }
        }
    }
}
