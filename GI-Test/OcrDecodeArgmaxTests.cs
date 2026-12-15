using System;
using System.Collections.Generic;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PaddleOCRSharp;

namespace GI_Test
{
    /// <summary>
    /// DecodeText's argmax per time step must pick the same class as the plain loop it replaced, on every row: the
    /// first index among equal maxima, NaN never chosen, +0 and -0 equal, nothing above float.MinValue meaning blank.
    /// The reference below is that loop, word for word.
    /// </summary>
    [TestClass]
    public class OcrDecodeArgmaxTests
    {
        // PP-OCRv6 Small's class count (18,708 characters + blank + space): the width every real row has.
        private const int RealClassCount = 18_710;

        [TestMethod]
        public void DecodeText_EqualsTheScalarLoop_OnSoftmaxRowsOfTheRealWidth()
        {
            var labels = Labels(RealClassCount - 2);
            var random = new Random(20261214);
            foreach (int steps in new[] { 1, 40, 200 })
            {
                var data = new float[steps * RealClassCount];
                for (int n = 0; n < steps; n++)
                    FillSoftmaxLike(data.AsSpan(n * RealClassCount, RealClassCount), random);
                AssertSameDecode(data, steps, RealClassCount, labels);
            }
        }

        [TestMethod]
        public void DecodeText_TakesTheFirstOfEqualMaxima_InEveryLaneAndInTheTail()
        {
            // Widths around the vector sizes (8 floats in 256 bits, 16 in 512) and the real width, so ties land in
            // the same lane, in other lanes and in the back-shifted last vector that reads some elements twice.
            // Which path this run takes (DOTNET_EnableAVX2=0 or DOTNET_EnableHWIntrinsic=0 select the others):
            Console.WriteLine($"argmax ties on Vector512 {System.Runtime.Intrinsics.Vector512.IsHardwareAccelerated}, " +
                $"Vector256 {System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated}, Vector128 {System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated}");
            foreach (int width in new[] { 2, 7, 8, 9, 15, 16, 17, 31, 33, 64, 65, RealClassCount })
            {
                var labels = Labels(Math.Max(0, width - 2));
                var rows = new List<float[]>();
                for (int first = 0; first < Math.Min(width, 40); first++)
                {
                    foreach (int gap in new[] { 1, 7, 8, 16, width - 1 - first })
                    {
                        int second = first + gap;
                        if (gap <= 0 || second >= width) continue;
                        var row = new float[width];
                        Array.Fill(row, 0.001f);
                        row[first] = 0.4f;
                        row[second] = 0.4f;
                        rows.Add(row);
                    }
                }
                var tail = new float[width];
                Array.Fill(tail, 0.25f);
                rows.Add(tail);

                foreach (float[] row in rows)
                    AssertSameDecode(row, 1, width, labels);
                // As one tensor too, so the CTC collapse sees the tie-broken indices in sequence.
                if (rows.Count > 0)
                    AssertSameDecode(Concat(rows, width), rows.Count, width, labels);
            }
        }

        [TestMethod]
        public void DecodeText_KeepsTheLoopsAnswer_WhereIndexOfMaxIsDocumentedToDiffer()
        {
            const int width = 37;
            var labels = Labels(width - 2);
            var rows = new List<float[]>
            {
                Row(width, 0.01f, (3, float.NaN), (9, 0.9f)),                       // NaN before the maximum
                Row(width, 0.01f, (9, 0.9f), (30, float.NaN)),                      // NaN after it
                Row(width, float.NaN),                                              // only NaN
                Row(width, -0f, (4, 0f)),                                           // -0 first, then +0: equal for the loop
                Row(width, 0f, (2, -0f)),                                           // +0 first
                Row(width, -1f, (5, -0f), (6, 0f)),                                 // the maximum is zero, both signs
                Row(width, float.NegativeInfinity),                                 // nothing above float.MinValue
                Row(width, float.NegativeInfinity, (8, float.MinValue)),            // the loop's start value itself
                Row(width, float.MinValue, (11, float.MinValue)),
                Row(width, float.NegativeInfinity, (12, -3e38f)),                   // above float.MinValue: a real maximum
                Row(width, 0.01f, (0, float.PositiveInfinity), (7, float.PositiveInfinity)),
                Row(width, -5f, (20, -1f), (21, -1f)),                              // negative scores, tie
            };
            foreach (float[] row in rows)
                AssertSameDecode(row, 1, width, labels);
            AssertSameDecode(Concat(rows, width), rows.Count, width, labels);
        }

        [TestMethod]
        public void DecodeText_WithNoClasses_IsBlankLikeTheLoop()
        {
            var output = new DenseTensor<float>(new[] { 1, 3, 0 });
            var decoded = PaddleOCREngine.DecodeText(output, Array.Empty<string>());
            Assert.AreEqual(string.Empty, decoded.Text);
            Assert.AreEqual(0f, decoded.Score);
        }

        private static void AssertSameDecode(float[] data, int steps, int width, IReadOnlyList<string> labels)
        {
            var tensor = new DenseTensor<float>(data, new[] { 1, steps, width });
            (string Text, float Score) expected = ReferenceDecode(tensor, labels);
            (string Text, float Score) actual = PaddleOCREngine.DecodeText(tensor, labels);
            Assert.AreEqual(expected.Text, actual.Text, $"text, {steps} step(s) of width {width}");
            Assert.AreEqual(BitConverter.SingleToInt32Bits(expected.Score), BitConverter.SingleToInt32Bits(actual.Score),
                $"score {expected.Score:R} vs {actual.Score:R}, {steps} step(s) of width {width}");
        }

        // PaddleOCREngine.DecodeText before the vectorised argmax, word for word (the DenseTensor branch).
        private static (string Text, float Score) ReferenceDecode(DenseTensor<float> output, IReadOnlyList<string> labels)
        {
            var charCount = output.Dimensions[1];
            var labelCount = output.Dimensions[2];
            var text = new System.Text.StringBuilder(charCount);
            var lastIndex = 0;
            var score = 0f;
            var validChars = 0;
            var buffer = output.Buffer.Span;
            for (var n = 0; n < charCount; n++)
            {
                var maxIdx = 0;
                var maxVal = float.MinValue;
                var row = buffer.Slice(n * labelCount, labelCount);
                for (var i = 0; i < labelCount; i++)
                {
                    var val = row[i];
                    if (val > maxVal)
                    {
                        maxVal = val;
                        maxIdx = i;
                    }
                }

                if (maxIdx > 0 && !(n > 0 && maxIdx == lastIndex))
                {
                    score += maxVal;
                    validChars++;
                    if (maxIdx <= labels.Count)
                        text.Append(labels[maxIdx - 1]);
                    else if (maxIdx == labels.Count + 1)
                        text.Append(' ');
                }

                lastIndex = maxIdx;
            }

            return (text.ToString(), validChars > 0 ? score / validChars : 0f);
        }

        // A softmax over random logits, with the blank class often winning, as the recogniser's rows look.
        private static void FillSoftmaxLike(Span<float> row, Random random)
        {
            int peak = random.Next(4) == 0 ? 0 : random.Next(row.Length);
            float max = float.MinValue;
            for (int i = 0; i < row.Length; i++)
            {
                row[i] = (float)(random.NextDouble() * 4 - 8) + (i == peak ? 12f : 0f);
                max = Math.Max(max, row[i]);
            }
            double sum = 0;
            for (int i = 0; i < row.Length; i++)
            {
                row[i] = MathF.Exp(row[i] - max);
                sum += row[i];
            }
            for (int i = 0; i < row.Length; i++)
                row[i] = (float)(row[i] / sum);
        }

        private static float[] Row(int width, float fill, params (int Index, float Value)[] set)
        {
            var row = new float[width];
            Array.Fill(row, fill);
            foreach (var (index, value) in set) row[index] = value;
            return row;
        }

        private static float[] Concat(List<float[]> rows, int width)
        {
            var data = new float[rows.Count * width];
            for (int i = 0; i < rows.Count; i++) rows[i].CopyTo(data, i * width);
            return data;
        }

        private static IReadOnlyList<string> Labels(int count)
        {
            var labels = new string[count];
            for (int i = 0; i < count; i++) labels[i] = ((char)('a' + i % 26)).ToString() + (i / 26);
            return labels;
        }
    }
}
