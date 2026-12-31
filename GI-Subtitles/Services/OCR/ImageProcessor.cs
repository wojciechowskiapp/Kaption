using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using OpenCvSharp;
using PaddleOCRSharp;
using GI_Subtitles.Core.Cache;
using GI_Subtitles.Core.Pooling;
using GI_Subtitles.Models;
using GI_Subtitles.Services.OCR.Classification;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.OCR
{
    public class ImageProcessor
    {
        // By default OpenCV wakes every core for each small picture, and they spin waiting for the next one while the game needs them.
        private const int OpenCvThreads = 2;

        static ImageProcessor() => Cv2.SetNumThreads(OpenCvThreads);

        public static Mat PreprocessToBinary(Mat src) => PreprocessToBinary(src, out _);

        public static Mat PreprocessToBinary(Mat src, out int foreground, bool rejectFades = false)
        {
            foreground = 0;
            if (src == null || src.Empty())
            {
                return null;
            }

            Mat gray = MatPool.Default.Rent(src.Rows, src.Cols, MatType.CV_8UC1), binary = null;
            try
            {
                binary = MatPool.Default.Rent(src.Rows, src.Cols, MatType.CV_8UC1);
                Cv2.CvtColor(src, gray, ColorConversionCodes.BGR2GRAY);
                Cv2.Threshold(gray, binary, 220, 255, ThresholdTypes.Binary);
                foreground = Cv2.CountNonZero(binary);
                // When even losing every bright pixel would not trigger a read, look for dimmer letters.
                // Games that reject fading lines measure their evidence at 220.
                if (!rejectFades && BinaryFrameMetrics.NormalizedChangeRatio(foreground, foreground, 0, src.Rows * src.Cols)
                    <= OcrTriggerGate.DefaultChangeThreshold)
                {
                    Cv2.Threshold(gray, binary, 180, 255, ThresholdTypes.Binary);
                    foreground = Cv2.CountNonZero(binary);
                }
                return binary;
            }
            catch (Exception ex) when (OcrMemoryBackoff.IsAllocationFailure(ex))
            {
                binary?.Dispose();
                throw; // the caller waits for memory instead of reading on without a baseline
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"PreprocessToBinary failed: {ex}");
                binary?.Dispose();
                return null;
            }
            finally
            {
                MatPool.Default.Return(gray);
            }
        }

        public static string ComputeRobustHash(OpenCvSharp.Mat srcMat)
        {
            if (srcMat == null) return string.Empty;

            using var gray = new OpenCvSharp.Mat();
            if (srcMat.Channels() == 3 || srcMat.Channels() == 4)
                Cv2.CvtColor(srcMat, gray, ColorConversionCodes.BGR2GRAY);
            else
                srcMat.CopyTo(gray);

            using var bin = new OpenCvSharp.Mat();
            Cv2.Threshold(gray, bin, 220, 255, ThresholdTypes.Binary);
            return HashOfBinary(bin);
        }

        /// <summary>Empty when nothing is lit: every dark picture would share one hash, and with it one cached line.</summary>
        public static string HashOfBinary(OpenCvSharp.Mat bin)
        {
            // OpenCV can bound the mask directly, without allocating a point for every lit pixel.
            Rect roi = Cv2.BoundingRect(bin);
            if (roi.Width == 0 || roi.Height == 0)
                return string.Empty;

            const int padding = 2;
            roi.X = Math.Max(0, roi.X - padding);
            roi.Y = Math.Max(0, roi.Y - padding);
            roi.Width = Math.Min(bin.Width - roi.X, roi.Width + padding * 2);
            roi.Height = Math.Min(bin.Height - roi.Y, roi.Height + padding * 2);

            using var cropped = new OpenCvSharp.Mat(bin, roi);
            using var resized = new OpenCvSharp.Mat();
            Cv2.Resize(cropped, resized, new OpenCvSharp.Size(9, 8), 0, 0, InterpolationFlags.Area);
            using var fingerprint = new OpenCvSharp.Mat();
            Cv2.Resize(cropped, fingerprint, new OpenCvSharp.Size(32, 16), 0, 0, InterpolationFlags.Area);

            // Area interpolation introduces grey levels even when the input is binary.
            var hash = new StringBuilder(64);

            unsafe
            {
                byte* ptr = (byte*)resized.DataPointer;
                int step = (int)resized.Step();

                for (int y = 0; y < 8; y++)
                {
                    byte* row = ptr + (y * step);
                    for (int x = 0; x < 8; x++)
                    {
                        hash.Append(row[x] > row[x + 1] ? '1' : '0');
                    }
                }
            }

            // Different long lines can share a 64-bit dHash.
            // Keep its noise tolerance and add a denser signature.
            ulong contentSignature = 14695981039346656037UL; // FNV-1a offset
            unsafe
            {
                byte* ptr = (byte*)fingerprint.DataPointer;
                int step = (int)fingerprint.Step();
                int rows = fingerprint.Rows;
                int cols = fingerprint.Cols;
                for (int y = 0; y < rows; y++)
                {
                    byte* row = ptr + y * step;
                    for (int x = 0; x < cols; x++)
                    {
                        contentSignature ^= row[x];
                        contentSignature *= 1099511628211UL;
                    }
                }
            }
            contentSignature ^= (uint)roi.Width;
            contentSignature *= 1099511628211UL;
            contentSignature ^= (uint)roi.Height;

            return $"{hash}-{contentSignature:X16}-{roi.Width:X4}{roi.Height:X4}";
        }

    }
}
