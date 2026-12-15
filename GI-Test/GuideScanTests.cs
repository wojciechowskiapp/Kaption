using System;
using System.Linq;
using System.Text.Json.Nodes;
using GI_Subtitles.Services.Characters;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class GuideScanTests
    {
        internal const string Feed = """
            {"schema":1,"game":"genshin","quests":[
              {"title":"With You","aliases":[],"en":"/quests/genshin-impact/with-you/","pl":"/pl/questy/genshin-impact/with-you/",
               "objectives":[{"en":"Go to Amakane Island","pl":"Udaj się na wyspę Amakane"}],"primogems":60,"rank":null},
              {"title":"Woven Wishes","aliases":[],"en":"/quests/genshin-impact/woven-wishes/","pl":null,
               "objectives":[{"en":"Talk to Kamisato Ayaka","pl":null}],"primogems":null,"rank":30}
            ]}
            """;

        [TestMethod]
        public void StopNeedsAReadableForegroundThreadWithoutForeignMouseCapture()
        {
            var stop = new IntPtr(7);
            Assert.IsFalse(GI_Subtitles.Views.QuestWatchWindow.AcceptsClick(false, IntPtr.Zero, stop));
            Assert.IsFalse(GI_Subtitles.Views.QuestWatchWindow.AcceptsClick(true, new IntPtr(9), stop));
            Assert.IsTrue(GI_Subtitles.Views.QuestWatchWindow.AcceptsClick(true, IntPtr.Zero, stop));
            Assert.IsTrue(GI_Subtitles.Views.QuestWatchWindow.AcceptsClick(true, stop, stop));
        }

        [TestMethod]
        public void WatchRejectsUnknownLockedExclusiveAndPresentationStates()
        {
            foreach (int state in new[] { -1, 0, 1, 3, 4, 7, 8 })
                Assert.IsFalse(GI_Subtitles.Views.QuestWatchWindow.AllowsStop(state));
            foreach (int state in new[] { 2, 5, 6 })
                Assert.IsTrue(GI_Subtitles.Views.QuestWatchWindow.AllowsStop(state));
        }

        [TestMethod]
        public void WatchEndsOnFocusLossSleepOrTimeoutAndDoesNotStackReads()
        {
            var watch = new QuestWatch(0);
            Assert.IsTrue(watch.TryBeginRead(0));
            watch.Finished(1500);
            Assert.IsFalse(watch.TryBeginRead(3000));
            Assert.IsTrue(watch.TryBeginRead(6500));
            Assert.IsTrue(watch.Check(250, true));
            Assert.IsFalse(watch.Check(500, false));
            Assert.IsFalse(watch.Check(750, true));
            Assert.IsFalse(new QuestWatch(0).Check(3000, true));
            watch = new QuestWatch(0);
            for (int tick = 0; tick < 45000; tick += 250) Assert.IsTrue(watch.Check(tick, true));
            Assert.IsFalse(watch.Check(45000, true));
        }

        [TestMethod]
        public void ASlowWatchReadCannotOverlapAnotherCapture()
        {
            var watch = new QuestWatch(0);
            Assert.IsTrue(watch.TryBeginRead(0));
            for (int tick = 250; tick < 8000; tick += 250)
            {
                Assert.IsTrue(watch.Check(tick, true));
                Assert.IsFalse(watch.TryBeginRead(tick));
            }
            watch.Finished(8000);
            Assert.IsFalse(watch.TryBeginRead(12999));
            Assert.IsTrue(watch.TryBeginRead(13000));
        }

        [TestMethod]
        public void DelayedCaptureCannotExtendTheForegroundHeartbeat()
        {
            var watch = new QuestWatch(0);
            Assert.IsTrue(watch.Check(250, true));
            Assert.IsTrue(watch.CanCapture(1700));
            Assert.IsFalse(watch.CanCapture(1751));
            Assert.IsFalse(watch.Check(1900, true));
            Assert.IsFalse(watch.CanCapture(2000));
            var stopped = new QuestWatch(0);
            Assert.IsFalse(stopped.Check(100, false));
            Assert.IsFalse(stopped.CanCapture(101));
        }

        [TestMethod]
        public void CaptureIsLimitedToUsableGameClientsAndExcludesThePlayerId()
        {
            var area = GuideScreen.Area(new System.Drawing.Rectangle(-1920, 0, 1920, 1080));
            Assert.AreEqual(-1920, area.Left);
            Assert.AreEqual(0, area.Right);
            Assert.AreEqual(0, area.Top);
            Assert.AreEqual(993, area.Bottom);
            Assert.IsTrue(area.Height > 900 && area.Height < 1000);
            Assert.IsTrue(GuideScreen.Area(new(0, 0, 80, 90)).IsEmpty);
            Assert.IsTrue(GuideScreen.Area(new(0, 0, 7680, 4320)).IsEmpty);
        }

        [TestMethod]
        public void CandidatesRequireCompleteNamesAndKeepAmbiguousIds()
        {
            CharacterRecord[] rows = [
                new() { Id = "a", Name = "Kamisato Ayaka" }, new() { Id = "b", Name = "Kamisato Ayaka" },
                new() { Id = "c", Name = "Amber" }
            ];
            var seen = GuideScan.Characters(rows, ["KAMISATO  AYAKA", "Ambergris", "Talk to Amber", "Kamisato Ayaka"]);
            CollectionAssert.AreEquivalent(new[] { "a", "b" }, seen.Select(x => x.Id).ToArray());
        }

        [TestMethod]
        public void MatchesDistinctiveObjectivesAndPreservesUnknownRewardsAndLanguageFallback()
        {
            var quests = QuestGuides.Parse(Feed);
            var polish = GuideScan.Quests(quests, ["Udaj sie na wyspe Amakane (0/1)"]).Single();
            Assert.AreEqual(60, polish.Primogems);
            Assert.AreEqual(polish, GuideScan.Quests(quests, ["Go to Amakane", "Island"]).Single());
            Assert.AreEqual("https://kaption.one/pl/questy/genshin-impact/with-you/", polish.Url(true));
            var english = GuideScan.Quests(quests, ["Talk to Kamisato Ayaka"]).Single();
            Assert.IsNull(english.Primogems);
            Assert.AreEqual("https://kaption.one/quests/genshin-impact/woven-wishes/", english.Url(true));
            Assert.AreEqual(0, GuideScan.Quests(quests, ["Talk to", "With", "Go to"]).Count);
            Assert.AreEqual(2, GuideScan.Quests(quests, ["With You", "Woven Wishes"]).Count);
        }

        [TestMethod]
        public void PolishTitlesAreOptionalAndDoNotMaskAliasesOrCollisions()
        {
            string localized = Feed.Replace("\"aliases\":[]", "\"titlePl\":\"Miasto Wolności\",\"aliases\":[\"City of Freedom\"]");
            var quests = QuestGuides.Parse(localized);
            Assert.AreEqual(2, GuideScan.Quests(quests, ["Miasto Wolnosci"]).Count);
            Assert.AreEqual("Miasto Wolności (With You)", quests[0].Label(true));
            Assert.AreEqual("With You", quests[0].Label(false));
            Assert.AreEqual("Miasto Wolności (Woven Wishes) (EN)", quests[1].Label(true));
            Assert.AreEqual("Woven Wishes (EN)", QuestGuides.Parse(Feed)[1].Label(true));
            Assert.AreEqual(2, GuideScan.Quests(quests, ["City of Freedom"]).Count);
            Assert.AreEqual(0, GuideScan.Quests(quests, ["Prolog Miasto Wolności"]).Count);
            Assert.AreEqual(1, GuideScan.Quests(quests, ["With You"]).Count);
            Assert.AreEqual(0, GuideScan.Quests(QuestGuides.Parse(Feed), ["Miasto Wolności"]).Count);
        }

        [TestMethod]
        public void StepLinksRequireOneRecognizedObjectiveAndAnExplicitStep()
        {
            var q = QuestGuides.Parse(Feed.Replace("\"en\":\"Go to", "\"step\":1,\"en\":\"Go to"))[0];
            const string goal = "Go to Amakane Island";
            Assert.AreEqual(q.Url(false) + "#s1", GuideScan.Quests([q], [goal]).Single().Url(false));
            Assert.AreEqual(q.Url(true), GuideScan.Quests([q], ["With You"]).Single().Url(true));
            var duplicate = q with { Objectives = [q.Objectives[0], q.Objectives[0] with { Step = 2 }] };
            Assert.AreEqual(q.Url(false), GuideScan.Quests([duplicate], [goal]).Single().Url(false));
        }

        private const string Device = "Tatara Tales: Purification Device";
        private const string Data = "Tatara Tales: Data Collection";
        private const string Chain = """
            {"schema":1,"game":"genshin","quests":[{
              "title":"Tatara Tales: Priority Investigation + 4","aliases":["Tatara Tales: Purification Device","Tatara Tales: Data Collection"],
              "en":"/quests/genshin-impact/tatara-tales-priority-investigation-to-functional-test-chain/","pl":null,
              "chapters":[{"en":"Tatara Tales: Priority Investigation","pl":null,"step":1},
                          {"en":"Tatara Tales: Purification Device","pl":"Tatara Tales: Urządzenie oczyszczające","step":4},
                          {"en":"Tatara Tales: Data Collection","pl":"Tatara Tales: Zbieranie danych","step":7}],
              "objectives":[{"en":"Talk to Xavier","step":1},{"en":"Place the beacons","step":2},{"en":"Report back to Xavier","step":3},
                            {"en":"Talk to Xavier","step":4},{"en":"Collect three Crystal Marrow","step":5},
                            {"en":"Talk to Xavier","step":6},{"en":"Talk to Xavier","step":7},{"en":"Retrieve the beacon","step":8},
                            {"en":"Report back to Xavier","step":9}]
            }]}
            """;

        [TestMethod]
        public void ChapterUsesExactBilingualTitleOrMoreSpecificObjectiveInTheSamePart()
        {
            var quests = QuestGuides.Parse(Chain);
            var q = quests.Single();
            string Link(params string[] labels) => GuideScan.Quests(quests, labels).Single().Url(true);
            Assert.AreEqual(q.Url(false) + "#s4", Link(Device));
            Assert.AreEqual(q.Url(false) + "#s4", Link("Tatara Tales: Urzadzenie oczyszczajace", Device));
            Assert.AreEqual(q.Url(false) + "#s5", Link(Device, "Collect three Crystal Marrow (0/3)"));
            Assert.AreEqual(q.Url(false) + "#s8", Link("Tatara Tales: Zbieranie danych", "Retrieve the beacon"));
            Assert.AreEqual(q.Url(false), Link(q.Title));
            Assert.AreEqual(0, GuideScan.Quests(quests, ["Purification Device", "Start " + Device]).Count);
        }

        [TestMethod]
        public void WrappedAndSeparateChapterLabelsIdentifyThePartEvenBesideTheGuideTitle()
        {
            var quests = QuestGuides.Parse(Chain);
            int? Step(params string[] labels) => GuideScan.Quests(quests, labels).Single().MatchedStep;
            Assert.AreEqual(4, Step("Tatara Tales:", "Purification Device"));
            Assert.AreEqual(4, Step("Tatara Tales: Urzadzenie", "oczyszczajace"));
            Assert.AreEqual(4, Step(quests[0].Title, Device));
            Assert.AreEqual(5, Step("Tatara Tales:", "Purification Device", "Collect three Crystal Marrow"));
            Assert.AreEqual(0, GuideScan.Quests(quests, ["Tatara Tales:", "Unrelated", "Purification Device"]).Count);
            Assert.IsNull(GuideScan.Quests([quests[0] with { TitlePl = Device }], ["Tatara Tales:", "Purification Device"]).Single().MatchedStep);
        }

        [TestMethod]
        public void ASharedChapterLabelOnlyBlocksAnchorsDependingOnThatLabel()
        {
            var chain = QuestGuides.Parse(Chain).Single();
            var other = QuestGuides.Parse(Feed)[0] with { Objectives = [new("Go to Amakane Island", null, 1)] };
            var separate = GuideScan.Quests([chain, other], [Device, "Go to Amakane Island"]);
            Assert.AreEqual(4, separate.Single(q => q.En == chain.En).MatchedStep);
            Assert.AreEqual(1, separate.Single(q => q.En == other.En).MatchedStep);

            var alias = other with { Aliases = [Device] };
            var shared = GuideScan.Quests([alias, chain], [Device, "Go to Amakane Island"]);
            Assert.IsNull(shared.Single(q => q.En == chain.En).MatchedStep);
            Assert.AreEqual(1, shared.Single(q => q.En == other.En).MatchedStep);
            var duplicate = other with { Objectives = [new(Device, null, 1)] };
            var ambiguous = GuideScan.Quests([duplicate, chain], ["Tatara Tales:", "Purification Device"]);
            Assert.AreEqual(2, ambiguous.Count);
            Assert.IsTrue(ambiguous.All(q => q.MatchedStep == null));
        }

        [TestMethod]
        public void WrappedSharedNamesKeepBothGuidesAndDoNotPickTheChapter()
        {
            var chain = QuestGuides.Parse(Chain).Single();
            var other = QuestGuides.Parse(Feed)[0] with { Objectives = [new("Go to Amakane Island", null, 1)] };
            foreach (var competing in new[] { other with { Aliases = [Device] }, other with { Title = Device }, other with { TitlePl = Device } })
            {
                foreach (string[] lines in new[] { new[] { Device }, new[] { "Tatara Tales:", "Purification Device" } })
                {
                    var ambiguous = GuideScan.Quests([competing, chain], lines);
                    Assert.AreEqual(2, ambiguous.Count);
                    Assert.IsTrue(ambiguous.All(q => q.MatchedStep == null));
                    var withGoal = GuideScan.Quests([competing, chain], [.. lines, "Go to Amakane Island"]);
                    Assert.IsNull(withGoal.Single(q => q.En == chain.En).MatchedStep);
                    Assert.AreEqual(1, withGoal.Single(q => q.En == competing.En).MatchedStep);
                }
            }
        }

        [TestMethod]
        public void OnlyVisibleIndependentEvidenceCanDisambiguateASharedChapter()
        {
            var chain = QuestGuides.Parse(Chain).Single();
            var other = QuestGuides.Parse(Feed)[0] with { Aliases = [Device] };
            const string translation = "Tatara Tales: Urządzenie oczyszczające";
            int? Step(QuestGuide q, QuestGuide rival, params string[] labels)
                => GuideScan.Quests([q, rival], labels).Single(m => m.En == q.En).MatchedStep;
            Assert.IsNull(Step(chain, other, Device));
            Assert.AreEqual(4, Step(chain, other, Device, translation));
            Assert.AreEqual(4, Step(chain, other, Device, "Tatara Tales:", "Urządzenie oczyszczające"));
            Assert.IsNull(Step(chain, other with { Aliases = [Device, translation] }, Device, translation));
            Assert.IsNull(Step(chain with { TitlePl = translation }, other, Device, translation));
        }

        [TestMethod]
        public void ALabelThatIsNotAChapterStillCountsAsSharedEvidence()
        {
            // The rival's objective names the chain's chapter and, in Polish, one of the chain's aliases.
            const string alias = "Purification Device Investigation";
            var chain = QuestGuides.Parse(Chain).Single();
            chain = chain with { Aliases = [.. chain.Aliases, alias] };
            var rival = QuestGuides.Parse(Feed)[0] with { Objectives = [new(Device, alias, 1)] };
            var both = GuideScan.Quests([chain, rival], [Device, alias]);
            Assert.AreEqual(2, both.Count);
            Assert.IsTrue(both.All(q => q.MatchedStep == null));
        }

        [TestMethod]
        public void ConflictsRepeatedObjectivesAndOverlappingChapterNamesKeepTheGuideAtTheTop()
        {
            var quests = QuestGuides.Parse(Chain);
            string Link(params string[] labels) => GuideScan.Quests(quests, labels).Single().Url(false);
            string top = quests.Single().Url(false);
            Assert.AreEqual(top, Link(Device, Data));
            Assert.AreEqual(top, Link(Device, "Talk to Xavier"));
            Assert.AreEqual(top, Link(Device, "Place the beacons"));
            Assert.AreEqual(top, Link(Device, "Collect three Crystal Marrow", Data));
            Assert.AreEqual(top, Link(Device, "Retrieve the beacon"));
            Assert.AreEqual(top, Link(Data, "Collect three Crystal Marrow"));
            Assert.AreEqual(top, Link(Data, "Report back to Xavier"));
            Assert.AreEqual(top, Link(Device, "Collect three Crystal Marrow", "Retrieve the beacon"));
            var collision = QuestGuides.Parse(Chain.Replace("Tatara Tales: Zbieranie danych", Device));
            Assert.AreEqual(top, GuideScan.Quests(collision, [Device]).Single().Url(false));
            var sameTitle = quests[0] with { Title = Device };
            Assert.AreEqual(top, GuideScan.Quests([sameTitle], [Device]).Single().Url(false));
            var other = QuestGuides.Parse(Feed)[0] with { Aliases = [Device] };
            var hits = GuideScan.Quests([quests[0], other], [Device]);
            Assert.AreEqual(2, hits.Count);
            Assert.IsTrue(hits.All(hit => hit.MatchedStep == null));
        }

        [TestMethod]
        public void InvalidChapterBoundariesLeaveExistingAliasSearchAvailable()
        {
            foreach (string step in new[] { "null", "-1", "1", "7", "1001", "4.5", "\"4\"" })
            {
                var quests = QuestGuides.Parse(Chain.Replace("oczyszczające\",\"step\":4", "oczyszczające\",\"step\":" + step));
                Assert.IsNull(quests.Single().Chapters);
                Assert.IsNull(GuideScan.Quests(quests, [Device]).Single().MatchedStep);
            }
        }

        [TestMethod]
        public void MalformedChapterTablesKeepLegacyAliasesAndObjectiveLinks()
        {
            var json = JsonNode.Parse(Chain);
            var row = json["quests"][0];
            var chapters = row["chapters"].AsArray();
            foreach (var invalid in new JsonNode[]
            {
                new JsonObject(),
                new JsonArray(chapters[0].DeepClone()),
                new JsonArray(chapters[1].DeepClone(), chapters[2].DeepClone()),
                new JsonArray(chapters[0].DeepClone(), null),
            })
            {
                row["chapters"] = invalid;
                Check(json.ToJsonString());
            }
            Check(Chain.Replace("\"pl\":\"Tatara Tales: Zbieranie danych\"", "\"pl\":42"));
            Check(Chain.Replace("\"Talk to Xavier\",\"step\":4", "\"Talk to Xavier\",\"step\":6")
                .Replace("\"Talk to Xavier\",\"step\":7", "\"Talk to Xavier\",\"step\":4"));

            static void Check(string body)
            {
                var quests = QuestGuides.Parse(body);
                Assert.IsNull(quests.Single().Chapters);
                Assert.IsNull(GuideScan.Quests(quests, [Device]).Single().MatchedStep);
                Assert.AreEqual(5, GuideScan.Quests(quests, ["Collect three Crystal Marrow"]).Single().MatchedStep);
            }
        }

        [TestMethod]
        public void OptionalBuiltIndex_MatchesEveryTitleAndKeepsBothLanguagePathsOnSite()
        {
            string path = Environment.GetEnvironmentVariable("KAPTION_TEST_QUEST_FEED");
            if (string.IsNullOrEmpty(path)) Assert.Inconclusive("Set KAPTION_TEST_QUEST_FEED to the public built index.");
            var quests = QuestGuides.Parse(System.IO.File.ReadAllText(path));
            Assert.IsTrue(quests.Length > 0);
            if (Environment.GetEnvironmentVariable("KAPTION_TEST_REQUIRE_CHAPTERS") == "1")
                Assert.IsTrue(quests.Any(q => q.Chapters is { Length: > 0 }));
            if (Environment.GetEnvironmentVariable("KAPTION_TEST_REQUIRE_POLISH_TITLES") == "1")
                Assert.IsTrue(quests.Any(q => !string.IsNullOrWhiteSpace(q.TitlePl)));
            foreach (var q in quests)
            {
                Assert.IsTrue(GuideScan.Quests(quests, [q.Title]).Any(hit => hit.En == q.En));
                if (!string.IsNullOrWhiteSpace(q.TitlePl))
                    Assert.IsTrue(GuideScan.Quests(quests, [q.TitlePl]).Any(hit => hit.En == q.En));
                foreach (var c in q.Chapters ?? [])
                {
                    foreach (string label in new[] { c.En, c.Pl }.Where(name => !string.IsNullOrWhiteSpace(name)))
                    {
                        var hits = GuideScan.Quests(quests, [label]);
                        var hit = hits.Single(h => h.En == q.En);
                        string key = GuideScan.Key(label);
                        int matchingParts = q.Chapters.Count(part => GuideScan.Key(part.En) == key || GuideScan.Key(part.Pl) == key);
                        bool title = GuideScan.Key(q.Title) == key || GuideScan.Key(q.TitlePl) == key;
                        bool unique = hits.Count == 1 && matchingParts == 1 && !title;
                        Assert.AreEqual(unique ? c.Step : null, hit.MatchedStep, label);
                        if (hit.MatchedStep.HasValue)
                        {
                            Assert.AreEqual(q.Url(false) + "#s" + c.Step, hit.Url(false));
                            Assert.AreEqual(q.Url(true) + "#s" + c.Step, hit.Url(true));
                        }
                    }
                }
                Assert.AreEqual("kaption.one", new Uri(q.Url(false)).Host);
                Assert.AreEqual("kaption.one", new Uri(q.Url(true)).Host);
            }
        }

        [TestMethod]
        public void RejectsWrongFeedsAndUntrustedLinks()
        {
            foreach (var bad in new[] { "//example.org/", "/quests/genshin-impact/../", "/quests/genshin-impact/%2f/", "/quests/genshin-impact/x/?q=a" })
                Assert.AreEqual(0, QuestGuides.Parse(Feed.Replace("/quests/genshin-impact/with-you/", bad)).Length);
            Assert.AreEqual(0, QuestGuides.Parse(Feed.Replace("genshin", "zzz")).Length);
            Assert.AreEqual(0, QuestGuides.Parse(Feed.Replace("schema\":1", "schema\":2")).Length);
            Assert.AreEqual(0, QuestGuides.Parse("{").Length);
        }
    }
}
