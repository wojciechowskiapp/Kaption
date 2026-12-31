using System;
using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Models;
using OpenCvSharp;
using PaddleOCRSharp;

namespace GI_Subtitles.Services.OCR.Classification
{
    /// <summary>
    /// In WuWa, sunlight can colour body text and pale scenery can hide the name's gold tint.
    /// Only the top row can be a speaker. Use its larger font as a second signal.
    /// </summary>
    public sealed class SpeakerRowTextBlockClassifier : ITextBlockClassifier
    {
        public static readonly SpeakerRowTextBlockClassifier Instance = new SpeakerRowTextBlockClassifier(filterJunk: false);

        public static readonly SpeakerRowTextBlockClassifier WithJunkFilter = new SpeakerRowTextBlockClassifier(filterJunk: true);

        // WuWa choices start at 0.75 of the crop. A 0.62 cutoff allows about 0.07 of off-centre placement.
        // Star Rail prompts start at 0.89 and choices at 0.68, while centred dialogue starts left of 0.5.
        internal const float SideRowStartFraction = 0.62f;

        // Relative to median WuWa body height, names measured 1.33× (p05
        // 1.04) and body rows 0.90–1.10× (p99 1.16).
        internal const float TallerNameRatio = 1.15f;

        /// <summary>Keep the centred name and body when other text shares their baseline.</summary>
        public static readonly SpeakerRowTextBlockClassifier Centred = new(filterJunk: false, centred: true);
        public static readonly SpeakerRowTextBlockClassifier CentredWithJunkFilter = new(filterJunk: true, centred: true);

        private readonly bool _centred;
        private readonly bool _filterJunk;

        private SpeakerRowTextBlockClassifier(bool filterJunk, bool centred = false)
        {
            _filterJunk = filterJunk;
            _centred = centred;
        }

        public DetectedTextResult Classify(Mat colorFrame, List<TextBlock> textBlocks)
        {
            var result = new DetectedTextResult();
            if (textBlocks == null || textBlocks.Count == 0)
                return result;

            bool hasFrame = colorFrame != null && !colorFrame.Empty();
            var usable = new List<TextBlockInfo>(textBlocks.Count);
            foreach (var block in textBlocks)
            {
                if (block == null || string.IsNullOrWhiteSpace(block.Text)) continue;
                if (block.BoxPoints == null || block.BoxPoints.Length < 4) continue;
                if (_filterJunk && OcrTextJunkFilter.IsJunk(block.Text)) continue;

                var info = OcrBlockGeometry.ToTextBlockInfo(block, isNpc: false);
                if (info.BoundingRect.Width <= 0 || info.BoundingRect.Height <= 0) continue;
                usable.Add(info);
            }
            if (_centred && hasFrame) KeepCentredColumn(usable, colorFrame.Width, colorFrame.Height);
            if (usable.Count == 0)
                return result;

            // Without the frame its width is unknown, so nothing counts as a side panel.
            bool hasColour = hasFrame;
            float sideStart = hasColour ? SideRowStartFraction * colorFrame.Width : float.MaxValue;

            var column = new List<List<TextBlockInfo>>();
            foreach (var row in GeometryTextBlockClassifier.GroupIntoRowBands(usable))
            {
                if (LeftEdge(row) < sideStart) column.Add(row);
            }
            if (column.Count == 0)
                return result;

            List<TextBlockInfo> head = column[0];
            bool headIsName = false;
            if (TrimmedLength(head) <= GeometryTextBlockClassifier.MaxSpeakerNameChars)
            {
                // A lone accent row can be a name waiting for the body to appear.
                if (column.Count > 1 && RowHeight(head) >= TallerNameRatio * MedianRowHeight(column))
                    headIsName = true;
                else if (hasColour)
                    headIsName = IsAccentRow(colorFrame, head);
            }

            // OCR can return fragments of a printed row in any order.
            foreach (var row in column)
            {
                bool isName = headIsName && ReferenceEquals(row, head);
                foreach (var info in row)
                {
                    info.IsNpcText = isName;
                    if (isName) result.NpcBlocks.Add(info);
                    else result.DialogueBlocks.Add(info);
                }
            }
            return result;
        }

        // A line being typed starts at its final left edge. Group it separately from choices beside the name.
        private static void KeepCentredColumn(List<TextBlockInfo> blocks, int width, int height)
        {
            // The speed gauge and the last cinematic row can both be centred at the bottom.
            blocks.RemoveAll(b => b.BoundingRect.Top >= 0.85f * height &&
                string.Concat(b.Text.Where(char.IsLetterOrDigit)).EndsWith("KMH", StringComparison.OrdinalIgnoreCase));

            // Words of one row are never more than a row height apart, and one row can come back as several boxes.
            var rows = new List<List<TextBlockInfo>>();
            foreach (var block in blocks.OrderBy(b => b.BoundingRect.Left))
            {
                var row = rows.Find(r => r.Exists(b => SameRow(b, block) && block.BoundingRect.Left - b.BoundingRect.Right <= Math.Min(b.BoundingRect.Height, block.BoundingRect.Height)));
                if (row == null) rows.Add([block]);
                else row.Add(block);
            }
            var text = rows.Where(r => r.Exists(b => InTheMiddle(b.BoundingRect.Left, b.BoundingRect.Right))
                || InTheMiddle(r[0].BoundingRect.Left, r.Max(b => b.BoundingRect.Right))).SelectMany(r => r).ToHashSet();
            // Drop a sign or a quest label beside finished text.
            foreach (var row in rows.Where(r => !text.Contains(r[0])))
                if (row[0].BoundingRect.Left >= SideRowStartFraction * width || row[0].BoundingRect.Top >= 0.85f * height ||
                    row.Exists(b => text.Any(c => SameRow(b, c)))) blocks.RemoveAll(row.Contains);

            bool InTheMiddle(float left, float right) => Math.Abs((left + right) / 2 - width / 2f) <= 0.14f * width;
        }

        private static bool SameRow(TextBlockInfo a, TextBlockInfo b) =>
            Math.Min(a.BoundingRect.Bottom, b.BoundingRect.Bottom) - Math.Max(a.BoundingRect.Top, b.BoundingRect.Top)
                > Math.Min(a.BoundingRect.Height, b.BoundingRect.Height) / 2f;

        private static bool IsAccentRow(Mat colorFrame, List<TextBlockInfo> row)
        {
            using var hsvFrame = new Mat();
            Cv2.CvtColor(colorFrame, hsvFrame, ColorConversionCodes.BGR2HSV);
            foreach (var block in row)
            {
                if (AccentColorTextBlockClassifier.IsColoredTextBlock(hsvFrame, block.BoxPoints)) return true;
            }
            return false;
        }

        private static float MedianRowHeight(List<List<TextBlockInfo>> column)
        {
            var heights = new List<float>(column.Count - 1);
            for (int i = 1; i < column.Count; i++) heights.Add(RowHeight(column[i]));
            heights.Sort();
            int mid = heights.Count / 2;
            return heights.Count % 2 == 1 ? heights[mid] : (heights[mid - 1] + heights[mid]) / 2f;
        }

        private static float RowHeight(List<TextBlockInfo> row)
        {
            float h = 0f;
            foreach (var block in row) h = Math.Max(h, block.BoundingRect.Height);
            return h;
        }

        private static float LeftEdge(List<TextBlockInfo> row)
        {
            float left = float.MaxValue;
            foreach (var block in row) left = Math.Min(left, block.BoundingRect.Left);
            return left;
        }

        private static int TrimmedLength(List<TextBlockInfo> row)
        {
            int total = 0;
            foreach (var block in row) total += block.Text.Trim().Length;
            return total;
        }
    }
}
