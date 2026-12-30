// DXGI rejects even a one-pixel overrun, forcing every OCR tick onto GDI until the region is redrawn.

using GI_Subtitles.Services.Validation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class CaptureRegionBoundsTests
    {
        // Reported on a single 2560×1440 monitor with a capture starting at (-14, 1104).
        private const int L = 0, T = 0, W = 2560, H = 1440;

        [TestMethod]
        public void TypedFrameMustReachAMonitorEvenInsideTheDesktopBounds()
        {
            System.Drawing.Rectangle[] screens = [new(-1920, 0, 1920, 1080), new(0, 500, 1920, 1080)];
            Assert.IsFalse(CaptureRegionBounds.TryFitTypedFrame(100, 40000, 800, 150, screens, out _));
            Assert.IsFalse(CaptureRegionBounds.TryFitTypedFrame(100, 100, 800, 150, screens, out _));
            Assert.IsTrue(CaptureRegionBounds.TryFitTypedFrame(-1500, 700, 800, 150, screens, out var frame));
            Assert.AreEqual(new System.Drawing.Rectangle(-1500, 700, 800, 150), frame);
        }

        [TestMethod]
        public void ATypedFrame_LosesOnlyWhatNoMonitorShows()
        {
            System.Drawing.Rectangle[] one = [new(L, T, W, H)], two = [new(0, 0, 1920, 1080), new(1920, 0, 1920, 1080)];
            Assert.IsTrue(CaptureRegionBounds.TryFitTypedFrame(-14, 1104, 2034, 304, one, out var frame));
            Assert.AreEqual(new System.Drawing.Rectangle(0, 1104, 2020, 304), frame, "the field report, typed");
            Assert.IsTrue(CaptureRegionBounds.TryFitTypedFrame(1000, 900, 1800, 400, two, out frame));
            Assert.AreEqual(new System.Drawing.Rectangle(1000, 900, 1800, 180), frame, "a game across two monitors keeps both halves");

            System.Drawing.Rectangle[] uneven = [new(0, 0, 1920, 1080), new(1920, 400, 1920, 1080)];
            Assert.IsTrue(CaptureRegionBounds.TryFitTypedFrame(1760, 100, 800, 400, uneven, out frame));
            Assert.AreEqual(new System.Drawing.Rectangle(1760, 100, 160, 400), frame, "nothing is shown above the lower monitor");
        }

        [TestMethod]
        public void ASlipOfTheMouse_IsNoDialogueFrame()
        {
            Assert.IsFalse(CaptureRegionBounds.HoldsDialogue(8, 8, 1080), "it would replace a frame that worked");
            Assert.IsFalse(CaptureRegionBounds.HoldsDialogue(120, 24, 2160));
            Assert.IsTrue(CaptureRegionBounds.HoldsDialogue(900, 60, 1080));
        }

        [TestMethod]
        public void RegionInsideTheDesktop_IsUnchanged()
        {
            Assert.IsTrue(CaptureRegionBounds.TryClamp(115, 1011, 2040, 420, L, T, W, H,
                out int x, out int y, out int w, out int h));
            Assert.AreEqual(115, x); Assert.AreEqual(1011, y);
            Assert.AreEqual(2040, w); Assert.AreEqual(420, h);
            Assert.IsFalse(CaptureRegionBounds.WasClamped(115, 1011, 2040, 420, x, y, w, h));
        }

        [TestMethod]
        public void TheFieldReport_IsTrimmedBackOntoTheDesktop()
        {
            Assert.IsTrue(CaptureRegionBounds.TryClamp(-14, 1104, 2034, 304, L, T, W, H,
                out int x, out int y, out int w, out int h));

            Assert.AreEqual(0, x, "Negative X is what DXGI rejects; it must land on the desktop edge.");
            Assert.AreEqual(1104, y, "Y was already valid and must not move.");
            Assert.AreEqual(2020, w, "The far edge must stay put: -14+2034 = 2020, so width shrinks by the 14 lost.");
            Assert.AreEqual(304, h);
            Assert.IsTrue(CaptureRegionBounds.WasClamped(-14, 1104, 2034, 304, x, y, w, h));
        }

        [TestMethod]
        public void ClippingMovesTheOriginWithoutDraggingTheFarEdge()
        {
            // Clamping size and origin separately shifts the right edge from 2600 to 2660.
            Assert.IsTrue(CaptureRegionBounds.TryClamp(-60, -40, 2660, 500, L, T, W, H,
                out int x, out int y, out int w, out int h));
            Assert.AreEqual(0, x); Assert.AreEqual(0, y);
            Assert.AreEqual(2560, w, "Right edge was 2600, clipped to the 2560 desktop bound.");
            Assert.AreEqual(460, h, "Bottom edge was 460 and is inside the desktop, so it stays.");
        }

        [TestMethod]
        public void RegionRunningOffTheRightEdge_IsTrimmed()
        {
            Assert.IsTrue(CaptureRegionBounds.TryClamp(2400, 100, 400, 200, L, T, W, H,
                out int x, out int y, out int w, out int h));
            Assert.AreEqual(2400, x);
            Assert.AreEqual(160, w, "2400+400 = 2800, past the 2560 edge.");
            Assert.AreEqual(200, h);
        }

        [TestMethod]
        public void RegionEntirelyOffDesktop_IsRefused()
        {
            Assert.IsFalse(CaptureRegionBounds.TryClamp(-900, 100, 400, 200, L, T, W, H,
                out _, out _, out _, out _),
                "Nothing survives the clip, so there is no region to store.");
        }

        [TestMethod]
        public void SliverTooSmallToRead_IsRefused()
        {
            // Overlapping by 3 px is arithmetically valid and useless to OCR.
            Assert.IsFalse(CaptureRegionBounds.TryClamp(-397, 100, 400, 200, L, T, W, H,
                out _, out _, out _, out _),
                "3 px of surviving width is below MinDimension and must not be stored.");
        }

        [TestMethod]
        public void SecondMonitorLeftOfPrimary_IsAValidPlaceForNegativeCoordinates()
        {
            // Negative X is valid on a monitor left of the primary display.
            Assert.IsTrue(CaptureRegionBounds.TryClamp(-1800, 300, 800, 200, -1920, 0, 4480, 1440,
                out int x, out int y, out int w, out int h));
            Assert.AreEqual(-1800, x, "Negative is correct when the desktop starts at -1920.");
            Assert.AreEqual(800, w);
            Assert.IsFalse(CaptureRegionBounds.WasClamped(-1800, 300, 800, 200, x, y, w, h));
        }

        [TestMethod]
        public void DegenerateInput_IsRefusedRatherThanDividedBy()
        {
            Assert.IsFalse(CaptureRegionBounds.TryClamp(10, 10, 0, 100, L, T, W, H, out _, out _, out _, out _));
            Assert.IsFalse(CaptureRegionBounds.TryClamp(10, 10, 100, -5, L, T, W, H, out _, out _, out _, out _));
            Assert.IsFalse(CaptureRegionBounds.TryClamp(10, 10, 100, 100, L, T, 0, 0, out _, out _, out _, out _));
        }
    }
}
