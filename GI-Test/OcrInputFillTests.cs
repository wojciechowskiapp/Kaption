using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;
using PaddleOCRSharp;

namespace GI_Test
{
    /// <summary>
    /// The OCR input fills that replaced CvDnn.BlobFromImage (not in the slim runtime). At 08c6b511b they equalled it to the
    /// bit on the full runtime; pinned here: the recogniser's values by hash, the detector's planes around OpenCV's ConvertTo.
    /// </summary>
    [TestClass]
    public class OcrInputFillTests
    {
        // SHA-256 of CvDnn.BlobFromImage(Ramp(16, 16), 2.0 / 255.0, default, Scalar.All(127.5), false, false) on the
        // full OpenCV 4.14 runtime (GI-Test at 08c6b511b); numpy's float32 (b - 127.5) * (2/255) gives the same.
        private const string RecognitionRampGolden = "3bcc965bb0c2f1c8af8426b24e03a092b2c9934744c4af8028f65eb625183e1a";

        [TestMethod]
        public void RecognitionFill_GivesWhatBlobFromImageGave_ForEveryByteValue()
        {
            using Mat ramp = Ramp(16, 16);
            var actual = new float[3 * 256];
            PaddleOCREngine.FillRecognitionInput(ramp, actual);
            Assert.AreEqual(RecognitionRampGolden, Sha256(actual));
        }

        [TestMethod]
        public void RecognitionFill_PutsEveryPixelInItsPlane()
        {
            float[] value = RecognitionValueOfEveryByte();
            using Mat wide = Noise(60, 3300, 29);
            using var notContinuous = new Mat(wide, new Rect(17, 5, 3200, 48));
            Assert.IsFalse(notContinuous.IsContinuous(), "the cut must keep its parent's row stride");
            foreach (Mat image in new[] { Noise(37, 61, 7), Noise(48, 320, 11), notContinuous, RealRecognitionInput() })
            {
                int rows = image.Rows, cols = image.Cols, plane = rows * cols;
                var actual = new float[3 * plane];
                PaddleOCREngine.FillRecognitionInput(image, actual);
                for (int y = 0; y < rows; y++)
                    for (int x = 0; x < cols; x++)
                    {
                        Vec3b pixel = image.At<Vec3b>(y, x);
                        for (int c = 0; c < 3; c++)
                            AssertBits(value[pixel[c]], actual[c * plane + y * cols + x], $"recognition {cols}x{rows} at ({x},{y}) channel {c}");
                    }
                if (!ReferenceEquals(image, notContinuous)) image.Dispose();
            }
        }

        [TestMethod]
        public void DetectionFill_IsEachChannelConvertedAsBefore_InTheSwappedPlane()
        {
            var mean = new[] { 0.485f, 0.456f, 0.406f };
            var std = new[] { 0.229f, 0.224f, 0.225f };
            var scale = 1.0f / 255.0f;
            foreach (Mat image in new[] { Ramp(16, 16), Noise(37, 61, 17), Noise(224, 960, 19), Noise(7, 5, 23), RealDetectionInput() })
            {
                using (image)
                {
                    int plane = image.Rows * image.Cols;
                    var actual = new float[3 * plane];
                    PaddleOCREngine.FillDetectionInput(image, actual);
                    Mat[] channels = image.Split();
                    try
                    {
                        for (int i = 0; i < 3; i++)
                        {
                            // The engine's normalisation before the change, word for word: in place on the split channel.
                            channels[i].ConvertTo(channels[i], MatType.CV_32FC1, scale / std[i], -mean[i] / std[i]);
                            var expected = new float[plane];
                            Marshal.Copy(channels[i].Data, expected, 0, plane);
                            // CvDnn.BlobFromImage(stdMat) with OpenCvSharp's default swapRB = true put channel i in plane 2 - i.
                            AssertBitwiseEqual(expected, actual.AsSpan((2 - i) * plane, plane), $"detection {image.Cols}x{image.Rows} channel {i}");
                        }
                    }
                    finally
                    {
                        foreach (Mat channel in channels) channel.Dispose();
                    }
                }
            }
        }

        [TestMethod]
        public void Fills_RefuseABufferThatIsTooSmall()
        {
            using Mat image = Ramp(4, 4);
            Assert.ThrowsExactly<ArgumentException>(() => PaddleOCREngine.FillRecognitionInput(image, new float[47]));
            Assert.ThrowsExactly<ArgumentException>(() => PaddleOCREngine.FillDetectionInput(image, new float[47]));
            using var gray = new Mat(4, 4, MatType.CV_8UC1, Scalar.All(9));
            Assert.ThrowsExactly<ArgumentException>(() => PaddleOCREngine.FillRecognitionInput(gray, new float[48]));
            Assert.ThrowsExactly<ArgumentException>(() => PaddleOCREngine.FillDetectionInput(gray, new float[48]));
        }

        // The recogniser's float for each byte value, read from a ramp whose hash is the golden one.
        private static float[] RecognitionValueOfEveryByte()
        {
            using Mat ramp = Ramp(16, 16);
            var filled = new float[3 * 256];
            PaddleOCREngine.FillRecognitionInput(ramp, filled);
            Assert.AreEqual(RecognitionRampGolden, Sha256(filled));
            return filled.AsSpan(0, 256).ToArray();
        }

        /// <summary>Every byte value 0-255 in every channel, each channel shifted so no two channels are equal.</summary>
        internal static Mat Ramp(int rows, int cols)
        {
            var mat = new Mat(rows, cols, MatType.CV_8UC3);
            for (int y = 0; y < rows; y++)
                for (int x = 0; x < cols; x++)
                {
                    int v = y * cols + x;
                    mat.At<Vec3b>(y, x) = new Vec3b((byte)v, (byte)(v + 85), (byte)(v + 170));
                }
            return mat;
        }

        /// <summary>Deterministic noise (xorshift32), so a failure names the same pixel on every machine.</summary>
        internal static Mat Noise(int rows, int cols, uint seed)
        {
            var mat = new Mat(rows, cols, MatType.CV_8UC3);
            var bytes = new byte[rows * cols * 3];
            uint s = seed;
            for (int i = 0; i < bytes.Length; i++)
            {
                s ^= s << 13; s ^= s >> 17; s ^= s << 5;
                bytes[i] = (byte)s;
            }
            Marshal.Copy(bytes, 0, mat.Data, bytes.Length);
            return mat;
        }

        // A real dialogue line, prepared the way RecognizeText prepares a crop: height 48, padded with mid-grey.
        private static Mat RealRecognitionInput()
        {
            using Mat area = HeroDialogueArea();
            using var line = new Mat(area, new Rect(area.Width / 4, area.Height / 3, area.Width / 2, Math.Max(8, area.Height / 4)));
            int width = (int)Math.Ceiling(48 * (line.Width / (double)line.Height));
            int bucket = PaddleOCREngine.GetRecognitionInputWidth(line.Width, line.Height, 48);
            var padded = new Mat(48, bucket, MatType.CV_8UC3, new Scalar(127.5, 127.5, 127.5));
            using (var content = new Mat(padded, new Rect(0, 0, Math.Min(width, bucket), 48)))
                Cv2.Resize(line, content, new Size(Math.Min(width, bucket), 48));
            return padded;
        }

        // The same picture prepared the way DetectTextRegions prepares it: long edge at most 960, padded to 32.
        private static Mat RealDetectionInput()
        {
            using Mat area = HeroDialogueArea();
            using Mat resized = PaddleOCREngine.ResizeImage(area, 960);
            return PaddleOCREngine.PadTo32(resized);
        }

        private static Mat HeroDialogueArea()
        {
            string assemblyRoot = Path.GetDirectoryName(typeof(OCRModelConfig).Assembly.Location);
            string repoRoot = Path.GetFullPath(Path.Combine(assemblyRoot, "..", "..", ".."));
            using Mat screenshot = Cv2.ImRead(Path.Combine(repoRoot, "docs", "screenshots", "hero-dialog.jpg"));
            Assert.IsFalse(screenshot.Empty(), "docs/screenshots/hero-dialog.jpg could not be read");
            using var area = new Mat(screenshot, new Rect(0, screenshot.Height * 3 / 4, screenshot.Width, screenshot.Height / 4));
            return area.Clone();
        }

        internal static void AssertBitwiseEqual(float[] expected, ReadOnlySpan<float> actual, string what)
        {
            Assert.AreEqual(expected.Length, actual.Length, $"{what}: length");
            for (int i = 0; i < expected.Length; i++)
                AssertBits(expected[i], actual[i], $"{what}: float {i}");
        }

        private static void AssertBits(float expected, float actual, string what)
        {
            if (BitConverter.SingleToInt32Bits(expected) != BitConverter.SingleToInt32Bits(actual))
                Assert.Fail($"{what}: expected {expected:R}, got {actual:R}");
        }

        internal static string Sha256(ReadOnlySpan<float> values)
            => Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(values))).ToLowerInvariant();
    }
}
