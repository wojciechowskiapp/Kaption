using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using GI_Subtitles.Services.Cards;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Codes;
using GI_Subtitles.Services.Community;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Guess;
using GI_Subtitles.Services.Stamina;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class SiteUrlTests
    {
        [TestMethod]
        public void CarryLanguageOnceWithoutChangingAnchorsOrOtherQueryBytes()
        {
            const string page = "https://kaption.one/characters/genshin-impact/";
            Assert.AreEqual(page + "?kaption_lang=pl#teams", SiteUrl.WithLanguage(page + "#teams", "pl-PL"));
            const string query = "?q=A%20B&mode=a+b%26c";
            string tagged = page + query + "&kaption_lang=en#s2";
            Assert.AreEqual(tagged, SiteUrl.WithLanguage(page + query + "#s2", "en-US"));
            Assert.AreEqual(tagged, SiteUrl.WithLanguage(tagged, "en-US"));
            Assert.AreEqual(tagged, SiteUrl.WithLanguage(page + query + "&kaption_lang=pl#s2", "en-US"));
            Assert.AreEqual(page, SiteUrl.WithLanguage(page, "ja-JP"));
            Assert.AreEqual(page, SiteUrl.WithLanguage(page, null));
        }

        [TestMethod]
        public void ExternalLinksDataAndSignInRemainUntouched()
        {
            foreach (string url in new[] { null, "not a URL", "http://kaption.one/", "https://kaption.one.example/",
                "https://kaption.one@other.test/", "https://api.kaption.one/", "https://kaption.one:444/",
                "https://kaption.one/api/auth/start", "https://kaption.one/data/quests/genshin.json",
                "https://kaption.one/auth/callback/", "https://kaption.one/download/",
                "https://kaption.one/releases/KaptionSetup.exe", "https://kaption.one/pl/pobierz/",
                "https://kaption.one/data/archive.zip?download=1", "https://kaption.one/download-return/" })
                Assert.AreEqual(url, SiteUrl.WithLanguage(url, "pl-PL"));
        }

        [TestMethod]
        public void RejectNonWebLaunchesAndKeepNoticesOnFailure()
        {
            foreach (string value in new[] { "file:///C:/test", "custom://other", "relative/path", "https://a@b.test/" })
                Assert.IsFalse(SiteUrl.IsWebAddress(value));
            Assert.IsTrue(SiteUrl.IsWebAddress("https://kaption.one/"));
            Assert.IsTrue(SiteUrl.IsWebAddress("https://x.com/KaptionOne"));
            Assert.IsFalse(GI_Subtitles.Views.MainWindow.TryOpenGuessLobby(_ => throw new InvalidOperationException()));
            Assert.IsTrue(GI_Subtitles.Views.MainWindow.TryOpenGuessLobby(_ => { }));
        }

        [TestMethod]
        public void LearnLinksCanCarryOnlyCourseCodesNeverThePlayersLines()
        {
            var now = DateTime.UtcNow;
            var recent = new LastShownLineTracker();
            recent.Record("Genshin", "pl", "The merchant quoted a price for player-123", "private", "private", "NPC", now);
            var lines = recent.Snapshot();
            var plan = new LearnPlan("auto", 30, "Genshin", lines, now);
            var url = SiteUrl.WithLanguage(plan.Url("pl-PL"), "pl-PL");
            StringAssert.Matches(url, new System.Text.RegularExpressions.Regex(
                @"\Ahttps://learn\.kaption\.one/pl/#study=genshin&minutes=30&topic=trade&pick=[0-9]{1,2}\z"));
            Assert.AreEqual("general", new LearnPlan("auto", 20, "StarRail", lines, now).Topic);
            Assert.AreEqual("general", new LearnPlan("auto", 20, "Genshin", lines, now.AddDays(1)).Topic);
            foreach (var (alias, canonical) in new[] { ("genshin", "Genshin"), ("Zenless", "ZZZ") })
            {
                recent.Record(alias, "pl", "Please follow the map", "private", "private", "NPC", now);
                Assert.AreEqual("exploration", new LearnPlan("auto", 20, canonical, recent.Snapshot(), now).Topic);
            }
            // Every scene has a "please" in it: without this a whole evening of trading opens a lesson about small talk.
            string TopicOf(params string[] said)
            {
                var evening = new LastShownLineTracker();
                foreach (string line in said) evening.Record("Genshin", "pl", line, "private", "private", "NPC", now);
                return new LearnPlan("auto", 20, "Genshin", evening.Snapshot(), now).Topic;
            }
            Assert.AreEqual("trade", TopicOf("What a fair price!", "Thanks for coming.", "Please, sit down.", "Tell me more."));
            Assert.AreEqual("dialogue", TopicOf("The rain has stopped.", "Please, sit down."));
            Assert.AreEqual("business", new LearnPlan("business", 40, "Genshin", lines, now).Track);
            var invalid = new LearnPlan("auto&uid=123", -1, "other#secret", lines, now);
            StringAssert.Matches(invalid.Url("en-US"), new System.Text.RegularExpressions.Regex(
                @"\Ahttps://learn\.kaption\.one/#study=archive&minutes=20&topic=general&pick=[0-9]{1,2}\z"));
        }

        [TestMethod]
        public void LocalizedResourcesAndPublicPageBuildersAcceptTheLanguageHint()
        {
            string root = Path.Combine(RenderTestKit.RepoRoot(), "GI-Subtitles");
            var resources = Directory.GetFiles(Path.Combine(root, "Resources"), "Strings.*.xaml");
            var pages = resources.SelectMany(file => XDocument.Load(file).Root.Elements())
                .Select(x => x.Value).Where(v => v.StartsWith("https://kaption.one/", StringComparison.Ordinal))
                .Select(v => v.Replace("{0}", "example")).ToList();
            Assert.IsTrue(pages.Count > 0);
            var game = GameRegistry.Current.FindByWireId("genshin");
            foreach (string culture in new[] { "pl-PL", "en-US" })
            {
                pages.Add(CharacterPageLink.PageUrl("genshin-impact", "chiori", culture));
                pages.Add(GuessLinks.RankedLobby(culture));
                pages.Add(CodesLinks.AllCodesUrl(game, culture));
                pages.Add(StaminaLinks.TimerUrl(game, culture));
                pages.Add(BuildCardLink.Url("genshin", "", culture));
            }
            foreach (string page in pages)
                StringAssert.Contains(SiteUrl.WithLanguage(page, "en-US"), "kaption_lang=en", page);
        }

        [TestMethod]
        public void NewBrowserLaunchesUseTheSharedHelper()
        {
            string root = Path.Combine(RenderTestKit.RepoRoot(), "GI-Subtitles");
            var files = Directory.EnumerateFiles(Path.Combine(root, "Views"), "*.cs", SearchOption.AllDirectories)
                .Append(Path.Combine(root, "App.xaml.cs"));
            foreach (string file in files)
            {
                if (Path.GetFileName(file) is "SiteUrl.cs" or "AppRestartPrompt.cs") continue;
                var source = string.Join(" ", File.ReadLines(file).Select(l => l.Trim()).Where(l => !l.StartsWith("//")));
                foreach (string launch in source.Split("Process.Start(").Skip(1))
                {
                    if (launch.StartsWith("\"explorer.exe\"") || launch.StartsWith("executablePath,") ||
                        launch.StartsWith("new ProcessStartInfo { FileName = logPath,") ||
                        launch.StartsWith("new ProcessStartInfo { FileName = \"explorer.exe\",")) continue;
                    Assert.Fail($"Use SiteUrl.Open for browser links in {Path.GetFileName(file)}. Review new local process launches separately.");
                }
            }
        }
    }
}
