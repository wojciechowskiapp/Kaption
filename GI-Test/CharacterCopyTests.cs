using System.Linq;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class CharacterCopyTests
    {
        [TestMethod]
        public void NothingToRead_NoGlanceHeading_FactsStayUnderTheHero()
        {
            // Bennett without AI data: one fact tile, no summary, no picture.
            var model = new CharacterOverviewModel
            {
                Name = "Bennett", Game = "genshin", ElementKey = "Pyro", Rarity = 4,
                Skills = new[] { new OverviewSkill { Kind = "ultimate", Name = "Fantastic Voyage", EnglishName = "Fantastic Voyage", Marker = "(Q)" } },
            };
            var vm = new CharacterOverviewViewModel(model);
            Assert.IsTrue(vm.HasGlance, "the key facts still show");
            Assert.AreEqual(1, vm.Facts.Count);
            Assert.IsFalse(vm.ShowGlanceHeading);
            Assert.IsFalse(vm.Sections.Any(s => s.Key == "Glance"), "no tab for a section without a heading");

            model.Guide = new[] { new OverviewGuideSection { Heading = "W skrócie", Body = "Bennett leczy i daje ATK." } };
            var withSummary = new CharacterOverviewViewModel(model);
            Assert.IsTrue(withSummary.ShowGlanceHeading);
            Assert.AreEqual("Glance", withSummary.Sections[0].Key);
        }
    }
}
