using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using GI_Subtitles.Services.Cards;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Codes;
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
