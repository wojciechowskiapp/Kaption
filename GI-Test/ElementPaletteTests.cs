using System.Windows.Media;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // ZZZ can use a nonbreaking space in “Auric Ink”. Palette keys use ordinary spaces.
    [TestClass]
    public class ElementPaletteTests
    {
        [TestMethod]
        public void Zzz_element_with_a_no_break_space_gets_the_same_hue_as_the_plain_spelling()
        {
            Color plain = ElementPalette.For("zzz", "Auric Ink");
            Color spaced = ElementPalette.For("zzz", "Auric Ink");

            Assert.AreEqual(plain, spaced);
            Assert.AreNotEqual(ElementPalette.For("zzz", "Not an element"), spaced, "the no-break space spelling must not fall back to the neutral hue");
        }

        [TestMethod]
        public void Order_ignores_the_no_break_space_too()
        {
            Assert.AreEqual(ElementPalette.Order("Auric Ink"), ElementPalette.Order("Auric Ink"));
        }
    }
}
