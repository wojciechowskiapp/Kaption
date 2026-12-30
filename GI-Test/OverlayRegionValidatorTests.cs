// Overlap can feed translated subtitles back into OCR.

using System.Windows;
using GI_Subtitles.Services.Validation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class OverlayRegionValidatorTests
    {
        [TestMethod]
        public void ParseRegion_ValidCsv_ReturnsRect()
        {
            var r = OverlayRegionValidator.ParseRegion(new[] { "100", "200", "300", "50" });
            Assert.AreEqual(100, r.X);
            Assert.AreEqual(200, r.Y);
            Assert.AreEqual(300, r.Width);
            Assert.AreEqual(50, r.Height);
        }

        [TestMethod]
        public void ParseRegion_NullOrShort_ReturnsEmpty()
        {
            Assert.IsTrue(OverlayRegionValidator.ParseRegion(null).IsEmpty);
            Assert.IsTrue(OverlayRegionValidator.ParseRegion(new string[] { }).IsEmpty);
            Assert.IsTrue(OverlayRegionValidator.ParseRegion(new[] { "1", "2", "3" }).IsEmpty);
        }

        [TestMethod]
        public void ParseRegion_NonInteger_ReturnsEmpty()
        {
            Assert.IsTrue(OverlayRegionValidator.ParseRegion(new[] { "a", "b", "c", "d" }).IsEmpty);
            Assert.IsTrue(OverlayRegionValidator.ParseRegion(new[] { "100", "200", "", "50" }).IsEmpty);
        }

        [TestMethod]
        public void ParseRegion_ZeroOrNegativeSize_ReturnsEmpty()
        {
            // Config can store an unset region as 0,0,0,0 or an empty entry.
            Assert.IsTrue(OverlayRegionValidator.ParseRegion(new[] { "100", "200", "0", "50" }).IsEmpty);
            Assert.IsTrue(OverlayRegionValidator.ParseRegion(new[] { "100", "200", "300", "0" }).IsEmpty);
            Assert.IsTrue(OverlayRegionValidator.ParseRegion(new[] { "100", "200", "-5", "50" }).IsEmpty);
        }

        [TestMethod]
        public void Check_NoOverlap_Safe()
        {
            var overlay = new Rect(0, 0, 100, 50);
            var region = new Rect(500, 500, 200, 100);
            var result = OverlayRegionValidator.Check(overlay, region, Rect.Empty, false);
            Assert.IsFalse(result.HasOverlap);
            Assert.AreEqual(OverlapRegionKind.None, result.Kind);
        }

        [TestMethod]
        public void Check_OverlayFullyInsideRegion_ReportsDialogue()
        {
            var overlay = new Rect(550, 520, 50, 20);
            var region = new Rect(500, 500, 200, 100);
            var result = OverlayRegionValidator.Check(overlay, region, Rect.Empty, false);
            Assert.IsTrue(result.HasOverlap);
            Assert.AreEqual(OverlapRegionKind.Dialogue, result.Kind);
            Assert.AreEqual(overlay, result.IntersectionRect);
        }

        [TestMethod]
        public void Check_PartialEdgeOverlap_IsStrict()
        {
            // Even a one-pixel overlap blacks out part of the OCR image.
            var overlay = new Rect(490, 500, 20, 50);   // right edge extends 10px into region
            var region = new Rect(500, 500, 200, 100);
            var result = OverlayRegionValidator.Check(overlay, region, Rect.Empty, false);
            Assert.IsTrue(result.HasOverlap);
            Assert.AreEqual(10.0, result.IntersectionRect.Width);
        }

        [TestMethod]
        public void Check_BordersTouching_NotAnOverlap()
        {
            // Touching edges have zero area, so they are safe.
            var overlay = new Rect(400, 500, 100, 100); // ends at x=500
            var region = new Rect(500, 500, 200, 100);   // starts at x=500
            var result = OverlayRegionValidator.Check(overlay, region, Rect.Empty, false);
            Assert.IsFalse(result.HasOverlap);
        }

        [TestMethod]
        public void Check_EmptyOverlay_Safe()
        {
            var result = OverlayRegionValidator.Check(
                Rect.Empty, new Rect(0, 0, 100, 50), Rect.Empty, false);
            Assert.IsFalse(result.HasOverlap);
        }

        [TestMethod]
        public void Check_AllRegionsEmpty_Safe()
        {
            var overlay = new Rect(100, 100, 200, 50);
            var result = OverlayRegionValidator.Check(
                overlay, Rect.Empty, Rect.Empty, false);
            Assert.IsFalse(result.HasOverlap);
        }

        [TestMethod]
        public void Check_BothOverlap_ReportsDialogue()
        {
            var overlay = new Rect(100, 100, 800, 50);
            var dialogue = new Rect(200, 100, 100, 50);
            var result = OverlayRegionValidator.Check(overlay, dialogue, new Rect(110, 110, 50, 50), false);
            Assert.IsTrue(result.HasOverlap);
            Assert.AreEqual(OverlapRegionKind.Dialogue, result.Kind);
        }

        [TestMethod]
        public void Check_OnlySecondaryOverlaps_ReportsSecondary()
        {
            var overlay = new Rect(100, 100, 200, 50);
            var dialogue = Rect.Empty;
            var secondary = new Rect(150, 100, 100, 50);
            var result = OverlayRegionValidator.Check(overlay, dialogue, secondary, false);
            Assert.IsTrue(result.HasOverlap);
            Assert.AreEqual(OverlapRegionKind.Secondary, result.Kind);
        }

        [TestMethod]
        public void CheckCsv_MalformedRegionsSkipped()
        {
            var overlay = new Rect(100, 100, 50, 50);
            var result = OverlayRegionValidator.Check(
                overlay,
                dialogueRegionCsv: new[] { "" },
                secondaryRegionCsv: null,
                overlayIsProjected: false);
            Assert.IsFalse(result.HasOverlap);
        }

        [TestMethod]
        public void CheckCsv_ValidCsvDetectsOverlap()
        {
            var overlay = new Rect(600, 500, 200, 100);
            var result = OverlayRegionValidator.Check(
                overlay,
                dialogueRegionCsv: new[] { "500", "450", "400", "200" }, // contains the overlay
                secondaryRegionCsv: null,
                overlayIsProjected: true);
            Assert.IsTrue(result.HasOverlap);
            Assert.AreEqual(OverlapRegionKind.Dialogue, result.Kind);
            Assert.IsTrue(result.OverlayWasProjected);
        }

        [TestMethod]
        public void Safe_FactoryPreservesProjectionFlag()
        {
            var r1 = OverlapCheckResult.Safe(new Rect(0, 0, 10, 10), projected: true);
            var r2 = OverlapCheckResult.Safe(new Rect(0, 0, 10, 10), projected: false);
            Assert.IsTrue(r1.OverlayWasProjected);
            Assert.IsFalse(r2.OverlayWasProjected);
            Assert.IsFalse(r1.HasOverlap);
            Assert.IsFalse(r2.HasOverlap);
        }

        // Live dragging calls projection at about 60 Hz. Match the layout engine without measuring WPF text.

        [TestMethod]
        public void Project_TypicalGenshinRegion_LandsAboveIt_NoOverlap()
        {
            // Model a bottom-aligned 1920×1080 dialogue area with negative vertical padding.
            var region = new Rect(200, 800, 1200, 200);
            var screen = new Rect(0, 0, 1920, 1080);
            var projected = OverlayRegionValidator.ProjectOverlayRect(
                captureRegionScreenPx: region,
                screenBoundsScreenPx: screen,
                dpiScale: 1.0,
                maxOverlayHeightPx: 80,
                maxOverlayWidthPx: 900,
                padVertical: -140,
                padHorizontal: 0);

            Assert.IsFalse(projected.IsEmpty);
            var intersection = projected;
            intersection.Intersect(region);
            Assert.IsTrue(intersection.IsEmpty, "Projected overlay must clear the region with default -140 pad.");
        }

        [TestMethod]
        public void Project_ZeroMaxHeight_FallsBackTo25PercentOfScreen()
        {
            var region = new Rect(200, 100, 1200, 200);
            var screen = new Rect(0, 0, 1920, 1080);
            var projected = OverlayRegionValidator.ProjectOverlayRect(
                captureRegionScreenPx: region,
                screenBoundsScreenPx: screen,
                dpiScale: 1.0,
                maxOverlayHeightPx: 0,       // auto
                maxOverlayWidthPx: 900,
                padVertical: 20,
                padHorizontal: 0);

            Assert.AreEqual(270, projected.Height, "25% of 1080 = 270.");
        }

        [TestMethod]
        public void Project_OverlayTrappedInsideTallRegion_Overlaps()
        {
            // If neither side has room, clamping can force the panel into the region.
            var region = new Rect(0, 0, 1920, 900);
            var screen = new Rect(0, 0, 1920, 1080);
            var projected = OverlayRegionValidator.ProjectOverlayRect(
                captureRegionScreenPx: region,
                screenBoundsScreenPx: screen,
                dpiScale: 1.0,
                maxOverlayHeightPx: 100,
                maxOverlayWidthPx: 900,
                padVertical: -140,
                padHorizontal: 0);

            var intersection = projected;
            intersection.Intersect(region);
            Assert.IsFalse(intersection.IsEmpty, "Overlay should have nowhere to go → overlaps.");
        }

        [TestMethod]
        public void Project_EmptyRegion_ReturnsEmpty()
        {
            var projected = OverlayRegionValidator.ProjectOverlayRect(
                captureRegionScreenPx: Rect.Empty,
                screenBoundsScreenPx: new Rect(0, 0, 1920, 1080),
                dpiScale: 1.0,
                maxOverlayHeightPx: 100,
                maxOverlayWidthPx: 900,
                padVertical: -140,
                padHorizontal: 0);
            Assert.IsTrue(projected.IsEmpty);
        }

        [TestMethod]
        public void Project_DpiScale_PreservesScreenPixelOutput()
        {
            // DPI conversion cancels out when both input and output are physical pixels.
            var region = new Rect(300, 1200, 1800, 300);     // physical px on a 2880x1620 screen
            var screen = new Rect(0, 0, 2880, 1620);         // physical px
            var projected150 = OverlayRegionValidator.ProjectOverlayRect(
                region, screen, dpiScale: 1.5,
                maxOverlayHeightPx: 100, maxOverlayWidthPx: 900,
                padVertical: -140, padHorizontal: 0);

            Assert.IsFalse(projected150.IsEmpty);
            Assert.IsTrue(projected150.Left >= 0);
            Assert.IsTrue(projected150.Top >= 0);
            Assert.IsTrue(projected150.Right <= screen.Right + 1);   // +1 for rounding
            Assert.IsTrue(projected150.Bottom <= screen.Bottom + 1);
        }
    }
}
