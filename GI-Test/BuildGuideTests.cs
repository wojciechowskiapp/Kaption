using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    /// <summary>
    /// The site's long build guide on the character page: read once, kept for offline, never in the way of the page, and never a
    /// second "best" beside the build table's own.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class BuildGuideTests
    {
        private const string Section = """
        {"schema":1,"game":"genshin","game_version":"7.3.0","stats":{"atk":"ATK Percentage"},
         "sets":{"s1":{"name":"Board Set","bonuses":[]},"s2":{"name":"Other Set","bonuses":[]}},
         "weapons":{"w1":{"name":"Board Spear","rarity":5},"w2":{"name":"Other Spear","rarity":5},"w3":{"name":"Cheap Spear","rarity":4}},
         "characters":[
          {"id":"1","name":"Hero","element":"Anemo","rarity":5,"weapon_type":"Polearm",
           "skills":[{"kind":"skill","name":"Wind Step","desc":{"t":"Dashes."}},
                     {"kind":"constellation","name":"First","desc":{"t":"One."}},{"kind":"constellation","name":"Second","desc":{"t":"Two."}}],
           "build":{"sets":[{"pieces":4,"ids":["s1"]}],"main_stats":[{"slot":"sands","stats":["atk"]}],"sub_stats":["atk"],"weapons":["w1"],"teammates":[]},
           "ai":{"en":{"guide":[{"heading":"Overview","body":"Old summary."},{"heading":"Build and why","body":"Old build."},{"heading":"Which constellations are worth it","body":"Old ranks."},{"heading":"Common mistakes","body":"Old mistakes."}]},
                 "priority":{"sets":["s1"],"weapons":["w1"],"skills":[0],"progression":[2]},
                 "teams":[{"name":{"en":"First"},"members":["1","2"],"why":{"en":"Old why."},"source":"ai"},
                          {"name":{"en":"Second"},"members":["1","3"],"why":{"en":"Another why."},"source":"ai"}]}},
          {"id":"2","name":"Friend","element":"Hydro","rarity":4,"weapon_type":"Bow","skills":[]},
          {"id":"3","name":"Healer","element":"Hydro","rarity":4,"weapon_type":"Bow","skills":[]}]}
        """;

        // ~Lead~ stands for {"en":"Lead en","pl":"Lead pl"}.
        private static string File_(string bestSet = "s1", string bestWeapon = "w1", string lead = "Lead", int schema = 1, string id = "1") => Regex.Replace($$"""
        {"schema":{{schema}},"game":"genshin","id":"{{id}}","slug":"hero","hash":"h","date":"2026-12-05",
         "take":{"lead":~{{lead}}~,"strengths":{"en":["Fast en"],"pl":["Fast pl"]},"weak":{"en":["Weak en"],"pl":["Weak pl"]},"buildIf":~If~,"skipIf":~Skip~},
         "weapons":[{"id":"{{bestWeapon}}","tag":~Best~,"text":~Weapon why~,"who":~Who~},
                    {"id":"w2","tag":~Tag~,"text":~Than above~,"who":~When~},
                    {"id":"gone","tag":~Tag~,"text":~x~,"who":~x~}],
         "sets":[{"id":"{{bestSet}}","tag":~Best~,"text":~Set why~,"who":~Who~},
                 {"id":"s2","tag":~Tag~,"text":~Than above~,"who":~When~}],
         "stats":{"lead":~Stats~,"facts":[{"k":~Sands~,"v":~ATK~}]},
         "f2p":{"weapon":"w3","set":"s1","team":["3","1"],"text":~Cheap~,"skip":{"en":["Not yet en"],"pl":["Not yet pl"]} },
         "upgrades":{"lead":~C1 only~,"items":[{"n":"C1","verdict":"pick","text":~One more charge~},{"n":"C2","verdict":"skip","text":~Little~}]},
         "skills":{"order":["Wind Step"],"text":{"en":"Wind Step first","pl":"Najpierw Wind Step"} },
         "buttons":~Press~,
         "variants":[
          {"id":"a","name":"Main","main":true,"team":["2","1"],"when":~Main when~,"how":~Main how~,"watch":~Main watch~},
          {"id":"b","name":"Other","main":false,"team":["1","3"],"when":~Other when~,"how":~Other how~,"watch":~Other watch~,
           "weapon":{"id":"w2","over":"w1"},"set":"s1","goals":~Goals~},
          {"id":"c","name":"Gone","main":false,"team":null,"when":~x~,"how":~x~,"watch":~x~}]}
        """, "~([^~]+)~", "{\"en\":\"$1 en\",\"pl\":\"$1 pl\"}");

        private static CharacterCatalog Catalog() => CharacterCatalog.Load(new MemoryStream(Encoding.UTF8.GetBytes(Section)), "genshin");

        private static CharacterOverviewModel Page(string file)
        {
            var catalog = Catalog();
            var hero = catalog.Find("1");
            var model = CharacterOverviewBuilder.Build(hero, catalog, null);
            CharacterOverviewBuilder.AddGuide(model, BuildGuide.Parse(file, "genshin", "1"), hero, catalog);
            return model;
        }

        private static CharacterOverviewViewModel View(string file, string language)
        {
            var vm = new CharacterOverviewViewModel(Page(file));
            vm.SetSiteLanguage(language);
            return vm;
        }

        private static TipRow Tip(CharacterOverviewViewModel vm, string key) => vm.Tips.SingleOrDefault(t => t.LabelKey.StartsWith(key, StringComparison.Ordinal));

        [TestMethod]
        [DataRow("pl", "Polish")]
        [DataRow("en", "English")]
        public void EveryPartStandsInTheSectionItExplains_InTheInterfaceLanguage(string language, string _)
        {
            var vm = View(File_(), language);
            string T(string s) => s + " " + language;

            Assert.AreEqual(T("Lead"), vm.Verdict.Lead);
            Assert.IsFalse(vm.Verdict.IsExpanded, "one sentence first");
            Assert.AreEqual(T("Set why"), Tip(vm, "Char_Tip_Set").Reasons.Single().Text);
            Assert.IsTrue(Tip(vm, "Char_Tip_Set").IsExpanded);
            Assert.AreEqual(T("Weapon why"), Tip(vm, "Char_Tip_Weapon").Reasons.Single().Text);
            Assert.AreEqual(T("Stats") + "|" + T("ATK"), string.Join("|", Tip(vm, "Char_Tip_MainStats").Reasons.Select(r => r.Text)));
            Assert.IsFalse(Tip(vm, "Char_Tip_MainStats").IsExpanded);
            StringAssert.Contains(Tip(vm, "Char_Tip_Leveling").Reasons.Single().Text, "Wind Step (E)", "a skill's name carries its key, as everywhere on the page");
            Assert.AreEqual("Other Spear: " + T("When"), string.Join("|", vm.OtherWeapons.Picks.Select(p => p.Name + ": " + p.When)), "a weapon the data lacks is left out");
            Assert.AreEqual("Other Set", vm.OtherSets.Picks.Single().Name);
            Assert.AreEqual("Cheap Spear|Board Set", string.Join("|", vm.Budget.Picks.Select(p => p.Name)));
            Assert.AreEqual(1, vm.Budget.TeamIndex, "a team is found by its members, in any order");
            Assert.AreEqual("pick|skip", string.Join("|", vm.Progression.Select(r => r.Verdict)));
            Assert.AreEqual(T("One more charge"), vm.Progression[0].Reason);
            Assert.AreEqual(T("C1 only"), vm.RanksLead);
            Assert.AreEqual(T("Press"), vm.Buttons);

            Assert.AreEqual(2, vm.Teams.Count, "a way without a listed team makes no card");
            Assert.AreEqual(T("Main when"), vm.Teams[0].Why, "the way replaces the team's older line");
            Assert.AreEqual(0, vm.Teams[0].Way.Swaps.Count);
            Assert.AreEqual("Other Spear", vm.Teams[1].Way.Swaps.Single().Name, "a set the build already wears is no change");
            Assert.AreEqual(T("Goals"), vm.Teams[1].Way.Stats.Single());
        }

        // The build table comes with the newest game data, the guide can be a version behind: one page never names two bests.
        [TestMethod]
        public void AGuideThatLeadsWithAnotherPick_GivesNoReasonsAndNoAlternatives()
        {
            var vm = View(File_(bestSet: "s2", bestWeapon: "w2"), "pl");
            Assert.AreEqual("Board Set", Tip(vm, "Char_Tip_Set").Text);
            Assert.AreEqual("Board Spear", Tip(vm, "Char_Tip_Weapon").Text);
            Assert.IsFalse(Tip(vm, "Char_Tip_Set").CanExpand || Tip(vm, "Char_Tip_Weapon").CanExpand);
            Assert.IsFalse(vm.OtherSets.CanExpand || vm.OtherWeapons.CanExpand);
            Assert.IsTrue(vm.HasVerdict && vm.HasBudget && vm.Teams[0].HasWay, "nothing else of the guide changes");
        }

        [TestMethod]
        public void ADamagedGuide_TakesNothingFromThePage()
        {
            var vm = View(File_(bestSet: "s2").Replace("\"sets\":[{\"id\":\"s2\"", "\"sets\":[null,{\"id\":\"s1\"")
                .Replace("\"n\":\"C1\"", "\"n\":\"C98\"").Replace("\"n\":\"C2\"", "\"n\":\"C99\""), "en");
            Assert.IsTrue(vm.HasVerdict, "the rest is read");
            Assert.IsFalse(View(File_().Replace("\"weapon\":\"w3\"", "\"weapon\":\"new\""), "en").HasBudget, "no advice about a weapon the page cannot name");
            Assert.IsFalse(Tip(vm, "Char_Tip_Set").CanExpand, "the second entry does not pass for the first");
            StringAssert.Contains(Tip(vm, "Char_Tip_WorthIt").Text, "Second", "the page's own advice on upgrades stays");
            Assert.IsTrue(vm.Guide.Any(g => g.Heading == "Which constellations are worth it"));
        }

        [TestMethod]
        public void TheOlderGuide_KeepsOnlyWhatTheLongOneDoesNotSay()
        {
            var catalog = Catalog();
            var plain = new CharacterOverviewViewModel(CharacterOverviewBuilder.Build(catalog.Find("1"), catalog, null));
            Assert.AreEqual("Old summary.", plain.Summary.Single().Text);
            Assert.AreEqual(3, plain.Guide.Count);
            StringAssert.Contains(Tip(plain, "Char_Tip_WorthIt").Text, "Second");
            Assert.IsFalse(plain.HasVerdict || plain.HasBudget || plain.Tips.Any(t => t.CanExpand) || plain.Teams.Any(t => t.HasWay), "without a file the page is as it was");

            var vm = View(File_(), "en");
            Assert.IsFalse(vm.HasSummary, "the verdict stands in its place");
            Assert.AreEqual("Overview|Common mistakes", string.Join("|", vm.Guide.Select(g => g.Heading)));
            Assert.AreEqual("First (C1)", Tip(vm, "Char_Tip_WorthIt").Text, "the checklist and the ladder name the same ranks");

            // The older "Build and why" speaks of its own first picks: where they are not the table's, it goes with or without a file.
            var other = CharacterCatalog.Load(new MemoryStream(Encoding.UTF8.GetBytes(Section.Replace("\"priority\":{\"sets\":[\"s1\"]", "\"priority\":{\"sets\":[\"s2\"]"))), "genshin");
            var model = CharacterOverviewBuilder.Build(other.Find("1"), other, null);
            Assert.IsFalse(model.Guide.Any(g => g.Heading == "Build and why"));

            // Playstyle lines stand on top only for a character with neither.
            var bullets = CharacterCatalog.Load(new MemoryStream(Encoding.UTF8.GetBytes(Regex.Replace(Section, "\"guide\":\\[.*?\\]", "\"playstyle\":[\"Old line.\"]"))), "genshin");
            var page = CharacterOverviewBuilder.Build(bullets.Find("1"), bullets, null);
            Assert.AreEqual("Old line.", new CharacterOverviewViewModel(page).Summary.Single().Text);
            CharacterOverviewBuilder.AddGuide(page, BuildGuide.Parse(File_(), "genshin", "1"), bullets.Find("1"), bullets);
            Assert.IsFalse(new CharacterOverviewViewModel(page).HasSummary);
        }

        // Two and two pieces of two sets wear no four-piece bonus, so the guide's words about four pieces of the first one stay away.
        [TestMethod]
        public void ABuildOfTwoSets_TakesNoReasonsWrittenForOne()
        {
            var catalog = CharacterCatalog.Load(new MemoryStream(Encoding.UTF8.GetBytes(Section.Replace("{\"pieces\":4,\"ids\":[\"s1\"]}", "{\"pieces\":2,\"combine\":true,\"ids\":[\"s1\",\"s2\"]}"))), "genshin");
            var hero = catalog.Find("1");
            var model = CharacterOverviewBuilder.Build(hero, catalog, null);
            CharacterOverviewBuilder.AddGuide(model, BuildGuide.Parse(File_(), "genshin", "1"), hero, catalog);
            var vm = new CharacterOverviewViewModel(model);
            Assert.AreEqual("Board Set + Other Set", Tip(vm, "Char_Tip_Set").Text);
            Assert.IsFalse(Tip(vm, "Char_Tip_Set").CanExpand || vm.OtherSets.CanExpand);
            Assert.IsTrue(Tip(vm, "Char_Tip_Weapon").CanExpand);
            Assert.IsTrue(model.Guide.Any(g => g.Heading == "Build and why"), "the older guide leads with the combination's first set");
        }

        [TestMethod]
        public async Task TheGuideIsAskedForOnceADay_AndTheCopyStaysThroughEveryFailure()
        {
            var download = BuildGuides.Download;
            string dir = Path.Combine(GameDataPaths.GameDir("genshin"), "build-guides");
            var asked = new List<string>();
            var catalog = Catalog();
            var model = CharacterOverviewBuilder.Build(catalog.Find("1"), catalog, null);
            var now = DateTime.UtcNow;
            Func<string> answer = () => File_();
            BuildGuides.Download = async (game, slug, _) => { asked.Add(game + "/" + slug); await Task.Yield(); return answer(); };
            BuildGuides.ForgetForTests();
            try
            {
                Assert.IsNull(BuildGuides.Cached(model));
                // The page and the Ctrl+Q window open the same character at the same moment.
                foreach (var guide in await Task.WhenAll(BuildGuides.LatestAsync(model, now), BuildGuides.LatestAsync(model, now))) Assert.IsNotNull(guide);
                Assert.AreEqual("genshin/hero", asked.Single());
                BuildGuides.ForgetForTests(); // the next start
                Assert.IsNotNull(await BuildGuides.LatestAsync(model, now.AddHours(23)));
                Assert.AreEqual(1, asked.Count, "the copy counts for a day, also after a restart");

                // Offline, signed out or over the limit: they all arrive as an exception.
                var later = now.AddHours(25);
                answer = () => throw new HttpRequestException("offline");
                Assert.IsNotNull(await BuildGuides.LatestAsync(model, later));
                Assert.IsNotNull(await BuildGuides.LatestAsync(model, later.AddMinutes(5)));
                Assert.AreEqual(2, asked.Count, "a failure waits before the next try");

                foreach (string bad in new[] { "<html>", File_(schema: 2), File_(id: "2"), File_(lead: new string('ą', BuildGuides.MaxBytes * 3 / 8)) })
                {
                    later = later.AddMinutes(20);
                    int before = asked.Count;
                    answer = () => bad;
                    StringAssert.Contains((await BuildGuides.LatestAsync(model, later)).Body, "Lead en", "an answer we cannot read never replaces the copy");
                    StringAssert.Contains(BuildGuides.Cached(model).Body, "Lead en");
                    Assert.AreEqual(before + 1, asked.Count, "and it is asked again after the short wait, not after a day");
                }

                BuildGuides.ForgetForTests();
                File.SetLastWriteTimeUtc(Path.Combine(dir, "hero.json"), now.AddHours(-25));
                answer = () => File_(lead: "New");
                Assert.IsTrue(await BuildGuides.UpdateAsync(model, catalog.Find("1"), catalog, new CharacterImageCache(dir, new HttpClient())), "the open page gets it");
                Assert.AreEqual("New pl", model.BuildGuide.Lead.Pick());
            }
            finally
            {
                BuildGuides.Download = download;
                BuildGuides.ForgetForTests();
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); // under the tests' own data folder (TestEnvironment)
            }
        }

        [TestMethod]
        public async Task ACharacterWithoutAGuide_LosesTheCopyAndIsNotAskedAboutAgain()
        {
            var download = BuildGuides.Download;
            string dir = Path.Combine(GameDataPaths.GameDir("genshin"), "build-guides");
            int asked = 0;
            var catalog = Catalog();
            var model = CharacterOverviewBuilder.Build(catalog.Find("1"), catalog, null);
            var now = DateTime.UtcNow;
            BuildGuides.Download = (_, _, _) => { asked++; return Task.FromResult<string>(null); };
            BuildGuides.ForgetForTests();
            try
            {
                Directory.CreateDirectory(dir);
                string copy = Path.Combine(dir, "hero.json");
                File.WriteAllText(copy, File_());
                File.SetLastWriteTimeUtc(copy, now.AddDays(-2));
                Assert.IsNull(await BuildGuides.LatestAsync(model, now));
                Assert.IsNull(await BuildGuides.LatestAsync(model, now.AddMinutes(1)));
                Assert.AreEqual(1, asked);
                Assert.IsFalse(File.Exists(copy));

                // A copy that cannot be deleted right now is not shown either.
                BuildGuides.ForgetForTests();
                File.WriteAllText(copy, File_());
                File.SetLastWriteTimeUtc(copy, now.AddDays(-2));
                using (File.Open(copy, FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.IsNull(await BuildGuides.LatestAsync(model, now));
                Assert.IsTrue(File.Exists(copy));
                Assert.IsNull(BuildGuides.Cached(model));
                Assert.IsNull(await BuildGuides.LatestAsync(model, now.AddMinutes(1)));
            }
            finally
            {
                BuildGuides.Download = download;
                BuildGuides.ForgetForTests();
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
        }
    }
}
