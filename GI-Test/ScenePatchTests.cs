using GI_Subtitles.Models;
using GI_Subtitles.Services.Rendering;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;

namespace GI_Test
{
    /// <summary>What stands under the translation instead of the game's letters.</summary>
    [TestClass]
    public class ScenePatchTests
    {
        private const string Line = "Whatever you say, my friend";

        // The game has printed so much of the line, in this grey. Returns what covers it.
        private static (ScenePatch Patch, byte[] Pixels) Print(string text, int grey)
        {
            using var frame = new Mat(140, 900, MatType.CV_8UC4, new Scalar(70, 45, 35, 255));
            var spot = new DialogueSpot();
            Cv2.PutText(frame, text, new Point(100, 84), HersheyFonts.HersheyDuplex, 1.2, new Scalar(grey, grey, grey, 255), 3, LineTypes.AntiAlias);
            int width = Cv2.GetTextSize(text, HersheyFonts.HersheyDuplex, 1.2, 3, out _).Width;
            var read = new DetectedTextResult();
            read.DialogueBlocks.Add(new TextBlockInfo { Text = text, BoundingRect = new(94, 46, width + 12, 50) });
            spot.Take(read, Line, frame.Width);
            var patch = new ScenePatch();
            patch.Read(frame, spot);
            Assert.IsNotNull(patch.Picture, "the letters are found");
            var pixels = new byte[patch.Picture.PixelWidth * patch.Picture.PixelHeight * 4];
            patch.Picture.CopyPixels(pixels, patch.Picture.PixelWidth * 4, 0);
            return (patch, pixels);
        }

        // Share of a stretch of the row that is covered. The rest is the game itself.
        private static double Covered((ScenePatch Patch, byte[] Pixels) shown, int left, int right)
        {
            int covered = 0, all = 0;
            for (int y = 58; y < 86; y += 2)
                for (int x = left; x < right; x += 2, all++)
                    if (shown.Pixels[((y - shown.Patch.Bounds.Y) / 2 * shown.Patch.Picture.PixelWidth + (x - shown.Patch.Bounds.X) / 2) * 4 + 3] > 200) covered++;
            return covered / (double)all;
        }

        [TestMethod]
        public void DimGreyLetters_AreCovered()
        {
            var shown = Print(Line, 140);
            Assert.IsTrue(Covered(shown, 104, 500) > .3);
        }

        [TestMethod]
        public void LineBeingTyped_IsCoveredWhereTheNextLettersCome_NotAllOver()
        {
            var shown = Print("Whatever you say", 250);
            double typed = Covered(shown, 104, 300), next = Covered(shown, 450, 600);
            Assert.IsTrue(next > .95, $"the next letters would flash through, {next:0.00}");
            Assert.IsTrue(typed < .85, $"the scene between the letters is gone, {typed:0.00}");
        }
    }
}
