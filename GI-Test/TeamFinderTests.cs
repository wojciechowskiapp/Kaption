using System;
using System.Linq;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.CharacterTeamIndexTests;

namespace GI_Test
{
    [TestClass]
    public class TeamFinderTests
    {
        internal static CharacterOverviewModel Example()
        {
            var roster = Catalog(
                Record(Columbina, "Columbina", "2025-12-24", "6.2",
                    Team("Lunar Bloom", "Księżycowy rozkwit", "official", new[] { Columbina, Nefer, Lauma, Nahida }),
                    Team("Lunar Electro", "Księżycowe Electro", "ai", new[] { Columbina, Flins, Ineffa, Sucrose })),
                Record(Flins, "Flins", "2025-10-01", "6.1"), Record(Ineffa, "Ineffa", "2025-07-30", "5.8"),
                Record(Sucrose, "Sucrose", "2020-09-28", "1.0"), Record(Nefer, "Nefer", "2025-10-22", "6.1"),
                Record(Lauma, "Lauma", "2025-09-10", "6.0"), Record(Nahida, "Nahida", "2022-11-02", "3.2"));
            return CharacterOverviewBuilder.Build(roster.Find(Columbina), roster, null);
        }

        [TestMethod]
        public void OnlyOwnedIdsCount_EvenForTheGuideCharacter()
        {
            var model = Example();
            Assert.AreEqual(0, TeamFinder.Match(model, Array.Empty<string>()).Count);
            var partial = TeamFinder.Match(model, new[] { Flins, Flins, Ineffa, Sucrose, "Columbina" }).Single();
            Assert.AreEqual(1, partial.Index);
            Assert.AreEqual("Columbina", partial.Missing);
            Assert.AreEqual("3 / 4", partial.Count);
            var all = TeamFinder.Match(model, new[] { Flins, Ineffa, Sucrose, Columbina, Lauma });
            Assert.IsTrue(all.First().Complete);
            Assert.AreEqual(1, all.First().Index);
            Assert.AreEqual("Nefer, Nahida", all.Last().Missing);
            Assert.AreEqual(0, all.Last().Index, "card order stays intact");
        }

        [TestMethod]
        public void MissingCatalogMember_DoesNotBecomeACompleteTeam()
        {
            var catalog = Roster();
            var model = CharacterOverviewBuilder.Build(catalog.Find(Lauma), catalog, null);
            Assert.AreEqual(0, TeamFinder.Match(model, catalog.Characters.Select(c => c.Id)).Count);
        }

        [TestMethod]
        public void TeamLink_UsesOnlyARealCharacterPageAndFollowsTheInterface()
        {
            var vm = new CharacterOverviewViewModel(Example());
            vm.SetSiteLanguage("pl-PL");
            Assert.AreEqual("https://kaption.one/pl/postacie/genshin-impact/columbina/#team", vm.TeamUrl);
            vm.SetSiteLanguage("en-US");
            Assert.AreEqual("https://kaption.one/characters/genshin-impact/columbina/#team", vm.TeamUrl);
            vm.Model.PageUrlEn = CharacterPageLink.HubUrl("genshin-impact", "Columbina", "en");
            Assert.AreEqual("", vm.TeamUrl);
        }
    }
}
