using System.Linq;
using System.Windows;
using GI_Subtitles.Services.QuickTranslate;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using AppConfig = GI_Subtitles.Core.Config.Config;
using Rectangle = System.Drawing.Rectangle;

namespace GI_Test
{
    [TestClass]
    public class QuickTranslateAreaTests
    {
        [TestMethod]
        public void NewPick_RemembersOnlyARead_AndKeepsTheOriginalGame()
        {
            const string legacy = QuickTranslateArea.ConfigKey;
            string[] keys = ["Game", legacy, legacy + ".Genshin", legacy + ".StarRail", legacy + ".PoE2"];
            var before = keys.ToDictionary(key => key, key => (object)AppConfig.Get<string>(key));
            try
            {
                foreach (string key in keys) AppConfig.Remove(key);
                AppConfig.Set("Game", "Genshin");
                var old = new Rectangle(2, 2, 24, 16);
                var picked = new Rectangle(4, 4, 64, 32);
                AppConfig.Set(legacy, QuickTranslateArea.Format(old));

                // A failed read must leave even the legacy fallback alone.
                var blank = new QuickTranslateArea.PendingPick(picked);
                blank.RememberIfRead(0);
                Assert.IsFalse(AppConfig.Has(legacy + ".Genshin"));
                Assert.IsTrue(QuickTranslateArea.TryLoad(out var restored));
                Assert.AreEqual(old, restored);

                // OCR can finish after a game switch. Reading an unmatched line is enough.
                var pending = new QuickTranslateArea.PendingPick(picked);
                Assert.IsFalse(AppConfig.Has(legacy + ".Genshin"));
                AppConfig.Set("Game", "StarRail");
                pending.RememberIfRead(1);
                Assert.IsFalse(AppConfig.Has(legacy + ".StarRail"));
                Assert.AreEqual(QuickTranslateArea.Format(picked), AppConfig.Get<string>(legacy + ".Genshin"));
                Assert.AreEqual(QuickTranslateArea.Format(old), AppConfig.Get<string>(legacy));

                // Repeat without an item area falls back to the picker, just like Ctrl+Q.
                Assert.IsFalse(QuickTranslateArea.TryLoad(out _, "PoE2"));
                new QuickTranslateArea.PendingPick(old, "PoE2").RememberIfRead(2);
                new QuickTranslateArea.PendingPick(picked, "PoE2").RememberIfRead(0);
                Assert.IsTrue(QuickTranslateArea.TryLoad(out var item, "PoE2"));
                Assert.AreEqual(old, item);
                Assert.IsFalse(AppConfig.Has(legacy + ".StarRail"));
            }
            finally { AppConfig.SetMany(before); }
        }

        [TestMethod]
        public void Repeat_UsesSeparateSelectionsPerGame_AndKeepsTheLegacyDialogueArea()
        {
            const string legacy = QuickTranslateArea.ConfigKey;
            string[] keys = ["Game", legacy, legacy + ".Genshin", legacy + ".StarRail", legacy + ".PoE", legacy + ".PoE2"];
            var before = keys.ToDictionary(key => key, key => (object)AppConfig.Get<string>(key));
            try
            {
                foreach (string key in keys) AppConfig.Remove(key);
                var old = new Rectangle(2, 2, 24, 16);
                var skill = new Rectangle(4, 4, 16, 16);
                var trace = new Rectangle(8, 8, 20, 16);
                AppConfig.Set(legacy, QuickTranslateArea.Format(old));
                AppConfig.Set("Game", "Genshin");
                Assert.IsTrue(QuickTranslateArea.TryLoad(out var restored));
                Assert.AreEqual(old, restored);
                QuickTranslateArea.Save(skill);
                AppConfig.Set("Game", "StarRail");
                QuickTranslateArea.Save(trace);
                Assert.IsFalse(QuickTranslateArea.TryLoad(out _, "PoE"), "The old dialogue area isn't an item.");
                QuickTranslateArea.Save(old, "PoE");
                Assert.IsFalse(QuickTranslateArea.TryLoad(out _, "PoE2"));
                QuickTranslateArea.Save(skill, "PoE2");
                Assert.IsTrue(QuickTranslateArea.TryLoad(out var item, "PoE"));
                Assert.AreEqual(old, item);
                Assert.IsTrue(QuickTranslateArea.TryLoad(out var starRail));
                Assert.AreEqual(trace, starRail);
                AppConfig.Set("Game", "Genshin");
                Assert.IsTrue(QuickTranslateArea.TryLoad(out var genshin));
                Assert.AreEqual(skill, genshin);
                Assert.AreEqual(QuickTranslateArea.Format(old), AppConfig.Get<string>(legacy));
            }
            finally { AppConfig.SetMany(before); }
        }

        [TestMethod]
        public void FrozenTooltip_UsesTheOriginalPixelsOnAMonitorLeftOfTheDesktop()
        {
            // The picker took focus and the tooltip has gone. The only copy is the unscaled snapshot.
            byte[] pixels = new byte[32 * 16 * 4];
            int offset = (32 * 5 + 9) * 4;
            pixels[offset + 2] = 235;
            pixels[offset + 3] = 255;
            var snapshot = System.Windows.Media.Imaging.BitmapSource.Create(
                32, 16, 144, 144, System.Windows.Media.PixelFormats.Bgra32, null, pixels, 32 * 4);
            var origin = new System.Drawing.Point(-32, -12);
            var crop = QuickTranslateArea.Crop(snapshot, origin, new Rectangle(-24, -8, 12, 8));
            try
            {
                Assert.IsNotNull(crop);
                Assert.AreEqual(235, crop.GetPixel(1, 1).R);
                Assert.IsNull(QuickTranslateArea.Crop(snapshot, origin, new Rectangle(-5, -8, 12, 8)));
            }
            finally { GI_Subtitles.Core.Pooling.BitmapPool.Default.Return(crop); }
        }

        [TestMethod]
        public void FromPicker_Cancel_IsRejected()
        {
            Assert.IsFalse(QuickTranslateArea.TryFromPicker(Rect.Empty, out var selection));
            Assert.AreEqual(Rectangle.Empty, selection);
        }

        [TestMethod]
        public void FromPicker_ClickJitter_IsRejected()
        {
            // A click without dragging can yield a 3×0 selection.
            Assert.IsFalse(QuickTranslateArea.TryFromPicker(new Rect(812, 640, 3, 0), out _));
        }

        [TestMethod]
        public void FromPicker_SubPixelHeight_IsRejected()
        {
            // Positive before rounding, zero after it.
            Assert.IsFalse(QuickTranslateArea.TryFromPicker(new Rect(812, 640, 300, 0.4), out var selection));
            Assert.AreEqual(Rectangle.Empty, selection);
        }

        [TestMethod]
        [DataRow(7.0, 7.0)]
        [DataRow(7.0, 300.0)]
        [DataRow(300.0, 7.0)]
        [DataRow(300.0, 7.4)]
        public void FromPicker_BelowMinSide_IsRejected(double width, double height)
        {
            Assert.IsFalse(QuickTranslateArea.TryFromPicker(new Rect(100, 100, width, height), out var selection));
            Assert.AreEqual(Rectangle.Empty, selection);
        }

        [TestMethod]
        public void FromPicker_MinSide_IsAccepted()
        {
            Assert.IsTrue(QuickTranslateArea.TryFromPicker(new Rect(100, 200, 8, 8), out var exact));
            Assert.AreEqual(new Rectangle(100, 200, 8, 8), exact);

            // The minimum applies to the rounded sides: 7.6 counts as 8.
            Assert.IsTrue(QuickTranslateArea.TryFromPicker(new Rect(10.4, 20.6, 7.6, 8.4), out var rounded));
            Assert.AreEqual(new Rectangle(10, 21, 8, 8), rounded);
        }

        [TestMethod]
        public void FromPicker_NormalPick_RoundsEachValue()
        {
            Assert.IsTrue(QuickTranslateArea.TryFromPicker(new Rect(1520.4, 880.6, 300.6, 48.4), out var selection));
            Assert.AreEqual(new Rectangle(1520, 881, 301, 48), selection);
        }

        [TestMethod]
        public void FromPicker_NegativeOrigin_IsAccepted()
        {
            // A monitor left of or above the primary has negative coordinates.
            Assert.IsTrue(QuickTranslateArea.TryFromPicker(new Rect(-1900.4, -200.6, 400, 120), out var selection));
            Assert.AreEqual(new Rectangle(-1900, -201, 400, 120), selection);
        }

        // WPF rejects negative dimensions except for Rect.Empty, which uses negative infinity.
        [TestMethod]
        [DataRow(double.NaN, 100.0, 300.0, 50.0)]
        [DataRow(100.0, double.NaN, 300.0, 50.0)]
        [DataRow(100.0, 100.0, double.NaN, 50.0)]
        [DataRow(100.0, 100.0, 300.0, double.NaN)]
        [DataRow(double.PositiveInfinity, 100.0, 300.0, 50.0)]
        [DataRow(double.NegativeInfinity, 100.0, 300.0, 50.0)]
        [DataRow(100.0, double.PositiveInfinity, 300.0, 50.0)]
        [DataRow(100.0, double.NegativeInfinity, 300.0, 50.0)]
        [DataRow(100.0, 100.0, double.PositiveInfinity, 50.0)]
        [DataRow(100.0, 100.0, 300.0, double.PositiveInfinity)]
        public void FromPicker_NonFinite_IsRejected(double x, double y, double width, double height)
        {
            Assert.IsFalse(QuickTranslateArea.TryFromPicker(new Rect(x, y, width, height), out var selection));
            Assert.AreEqual(Rectangle.Empty, selection);
        }
    }
}
