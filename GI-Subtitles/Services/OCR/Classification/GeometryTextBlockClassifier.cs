using System;
using System.Collections.Generic;
using GI_Subtitles.Models;
using OpenCvSharp;
using PaddleOCRSharp;

namespace GI_Subtitles.Services.OCR.Classification
{
    /// <summary>
    /// Both ZZZ layouts use white names. An attached name can prevent short dialogue from matching.
    /// When uncertain, keep the line in the body so the matcher still has a chance to split the header.
    /// </summary>
    public sealed class GeometryTextBlockClassifier : ITextBlockClassifier
    {
        public static readonly GeometryTextBlockClassifier Instance =
            new GeometryTextBlockClassifier();

        // Half a glyph separates ZZZ cinematic rows (37.5 px apart, 21.5 px tolerance) and comic rows (38 px, 19 px).
        // A full glyph can merge adjacent lines and distort their widths.
        internal const float RowBandCentreTolerance = 0.5f;

        // ZZZ name-to-body width ratios were 0.141 in cinematic frames
        // and 0.083 in comic frames. Allow up to 0.18.
        internal const float WidthRatioFullScore = 0.18f;

        // At 4K, “Not now.” spans 220 of 700 px (0.314).
        // A 0.32 cutoff gives it almost no width score.
        internal const float WidthRatioZeroScore = 0.32f;

        // The two ZZZ name character ratios were 0.052 and 0.027, both below 0.10.
        internal const float CharRatioFullScore = 0.10f;

        // “Not now.” has 8 characters against 41 (0.195), worth about 0.47 on this scale.
        internal const float CharRatioZeroScore = 0.28f;

        // Width varies less with sentence length. Outlines inflate name heights (1.195× and 1.152×),
        // and wide body boxes also appear centred.
        internal const float WidthWeight = 0.65f;

        // A short first line can resemble a name by character count alone.
        internal const float CharWeight = 0.35f;

        // Both ZZZ layouts score 1.0 and “Not now.” scores 0.19.
        // At 0.60, borderline widths need a strong count score.
        internal const float AcceptScore = 0.60f;

        // Long dialogue can make any first row seem short.
        // The 40-character cap allows Genshin's longest observed role (28).
        internal const int MaxSpeakerNameChars = 40;

        public DetectedTextResult Classify(Mat colorFrame, List<TextBlock> textBlocks)
        {
            var result = new DetectedTextResult();
            if (textBlocks == null || textBlocks.Count == 0)
                return result;

            var usable = new List<TextBlockInfo>(textBlocks.Count);
            foreach (var block in textBlocks)
            {
                if (block == null || string.IsNullOrWhiteSpace(block.Text)) continue;
                if (block.BoxPoints == null || block.BoxPoints.Length < 4) continue;

                var info = OcrBlockGeometry.ToTextBlockInfo(block, isNpc: false);
                if (info.BoundingRect.Width <= 0 || info.BoundingRect.Height <= 0) continue;
                usable.Add(info);
            }
            if (usable.Count == 0) return result;

            // HUD elements distort row widths.
            // If filtering would discard everything, score the original blocks.
            var kept = new List<TextBlockInfo>(usable.Count);
            foreach (var info in usable)
            {
                if (!OcrTextJunkFilter.IsJunk(info.Text)) kept.Add(info);
            }
            if (kept.Count == 0) kept = usable;

            List<List<TextBlockInfo>> bands = GroupIntoRowBands(kept);

            // A lone row can be unattributed ZZZ narration.
            if (bands.Count < 2)
            {
                AddAllAsDialogue(result, bands);
                return result;
            }

            var head = bands[0];

            float headWidth = UnionWidth(head);
            int headChars = TotalTrimmedLength(head);

            float widestBodyWidth = 0f;
            int bodyChars = 0;
            for (int i = 1; i < bands.Count; i++)
            {
                float w = UnionWidth(bands[i]);
                if (w > widestBodyWidth) widestBodyWidth = w;
                bodyChars += TotalTrimmedLength(bands[i]);
            }

            bool isSpeaker =
                headChars > 0 &&
                headChars <= MaxSpeakerNameChars &&
                widestBodyWidth > 0f &&
                bodyChars > 0 &&
                Score(headWidth / widestBodyWidth, headChars / (float)bodyChars) >= AcceptScore;

            if (!isSpeaker)
            {
                AddAllAsDialogue(result, bands);
                return result;
            }

            foreach (var block in head)
            {
                // Keep raw text if removing decoration would erase the name.
                string stripped = SpeakerNameDecoration.Strip(block.Text);
                if (stripped.Length > 0) block.Text = stripped;

                block.IsNpcText = true;
                result.NpcBlocks.Add(block);
            }

            for (int i = 1; i < bands.Count; i++)
            {
                foreach (var block in bands[i])
                {
                    block.IsNpcText = false;
                    result.DialogueBlocks.Add(block);
                }
            }

            return result;
        }

        // Gradual scores keep a single pixel from flipping a borderline decision.
        internal static float Score(float widthRatio, float charRatio)
        {
            return WidthWeight * Ramp(widthRatio, WidthRatioFullScore, WidthRatioZeroScore)
                 + CharWeight * Ramp(charRatio, CharRatioFullScore, CharRatioZeroScore);
        }

        private static float Ramp(float value, float full, float zero)
        {
            if (value <= full) return 1f;
            if (value >= zero) return 0f;
            return (zero - value) / (zero - full);
        }

        // Cinematic name and body boxes overlap by 7.3 px.
        // Group by vertical centre to preserve reading order.
        internal static List<List<TextBlockInfo>> GroupIntoRowBands(List<TextBlockInfo> blocks)
        {
            var bands = new List<List<TextBlockInfo>>();
            if (blocks == null || blocks.Count == 0) return bands;

            var sorted = new List<TextBlockInfo>(blocks);
            sorted.Sort((a, b) => OcrBlockGeometry.CentreY(a).CompareTo(OcrBlockGeometry.CentreY(b)));

            List<TextBlockInfo> current = null;
            float centreSum = 0f;
            float minHeight = 0f;

            foreach (var block in sorted)
            {
                float centre = OcrBlockGeometry.CentreY(block);
                float height = Math.Max(1f, block.BoundingRect.Height);

                if (current == null)
                {
                    current = new List<TextBlockInfo> { block };
                    centreSum = centre;
                    minHeight = height;
                    continue;
                }

                float bandCentre = centreSum / current.Count;
                float tolerance = RowBandCentreTolerance * Math.Min(minHeight, height);

                if (Math.Abs(centre - bandCentre) <= tolerance)
                {
                    current.Add(block);
                    centreSum += centre;
                    if (height < minHeight) minHeight = height;
                }
                else
                {
                    bands.Add(current);
                    current = new List<TextBlockInfo> { block };
                    centreSum = centre;
                    minHeight = height;
                }
            }

            if (current != null) bands.Add(current);

            foreach (var band in bands)
            {
                if (band.Count > 1)
                    band.Sort((a, b) => a.BoundingRect.Left.CompareTo(b.BoundingRect.Left));
            }

            return bands;
        }

        private static float UnionWidth(List<TextBlockInfo> band)
        {
            float left = float.MaxValue, right = float.MinValue;
            foreach (var block in band)
            {
                if (block.BoundingRect.Left < left) left = block.BoundingRect.Left;
                if (block.BoundingRect.Right > right) right = block.BoundingRect.Right;
            }
            return right > left ? right - left : 0f;
        }

        private static int TotalTrimmedLength(List<TextBlockInfo> band)
        {
            int total = 0;
            foreach (var block in band)
            {
                if (!string.IsNullOrEmpty(block.Text)) total += block.Text.Trim().Length;
            }
            return total;
        }

        private static void AddAllAsDialogue(DetectedTextResult result, List<List<TextBlockInfo>> bands)
        {
            foreach (var band in bands)
            {
                foreach (var block in band)
                {
                    block.IsNpcText = false;
                    result.DialogueBlocks.Add(block);
                }
            }
        }
    }
}
