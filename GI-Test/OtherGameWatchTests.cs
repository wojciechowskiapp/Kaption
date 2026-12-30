using System;
using System.Linq;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Startup;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class OtherGameWatchTests
    {
        private static string Looks(OtherGameWatch watch, int times, string front, bool loadedRuns = false, bool may = true)
        {
            string target = null;
            for (int i = 0; i < times; i++) target ??= watch.Look("Genshin", front, loadedRuns, may);
            return target;
        }

        [TestMethod]
        public void AnotherGameInFrontForAFewLooks_IsLoadedOnce()
        {
            var watch = new OtherGameWatch(null);
            Assert.IsNull(Looks(watch, OtherGameWatch.LooksInARow - 1, "WuWa"));
            Assert.AreEqual("WuWa", watch.Look("Genshin", "WuWa", false, true));
            Assert.IsNull(Looks(watch, 50, "WuWa"), "when no new copy started, it does not try every look");
        }

        [TestMethod]
        public void APassThroughAltTab_StartsTheCountAgain()
        {
            var watch = new OtherGameWatch(null);
            for (int i = 0; i < 10; i++)
            {
                Assert.IsNull(Looks(watch, OtherGameWatch.LooksInARow - 1, "WuWa"));
                Assert.IsNull(watch.Look("Genshin", null, false, true));
            }
            Assert.IsNull(Looks(watch, OtherGameWatch.LooksInARow - 1, "WuWa"));
            Assert.IsNull(watch.Look("Genshin", "ZZZ", false, true), "a third game counts from its own first look");
        }

        [TestMethod]
        public void TheLoadedGameKeepsKaption()
        {
            Assert.IsNull(Looks(new OtherGameWatch(null), 20, "WuWa", loadedRuns: true), "both games run");
            Assert.IsNull(Looks(new OtherGameWatch(null), 20, "genshin"), "its own game, whatever the case");
        }

        [TestMethod]
        public void ADialogOrADownload_OnlyPutsItOff()
        {
            var watch = new OtherGameWatch(null);
            Assert.IsNull(Looks(watch, 20, "WuWa", may: false));
            Assert.AreEqual("WuWa", watch.Look("Genshin", "WuWa", false, true));
        }

        [TestMethod]
        public void ACopyStartedByASwitchThatDidNotStick_DoesNotTryThatGameAgain()
        {
            // The choice was not saved: the new copy loaded the old game again and must not restart for ever.
            var watch = new OtherGameWatch(switchedTo: "WuWa");
            Assert.IsNull(Looks(watch, 100, "WuWa"));
            Assert.IsNull(watch.Look("Genshin", "Genshin", true, true));
            Assert.AreEqual("WuWa", Looks(watch, OtherGameWatch.LooksInARow, "WuWa"));
        }

        [TestMethod]
        public void AfterASwitch_AThirdGameStillLoads()
        {
            // Star Rail was opened, Kaption started again for it, and the player closed it before Kaption saw it.
            var watch = new OtherGameWatch(switchedTo: "Genshin");
            Assert.AreEqual("WuWa", Looks(watch, OtherGameWatch.LooksInARow, "WuWa"));
            watch = new OtherGameWatch(switchedTo: "WuWa");
            Assert.AreEqual("ZZZ", Looks(watch, OtherGameWatch.LooksInARow, "ZZZ"));
        }

        [TestMethod]
        public void TheWindowInFront_IsNamedByItsProcess_AndTheTitleWhereTheNameIsGeneric()
        {
            var games = GameRegionProfile.RegisteredProfiles;
            string Of(string image, string title, string listed = null) => GameProbe.GameOf(games, image, title, () => listed);
            string wuwa = GameRegionProfile.Get("wuwa").GameId, genshin = GameRegionProfile.Get("genshin").GameId;

            Assert.AreEqual(genshin, Of("GenshinImpact", "Genshin Impact"));
            Assert.AreEqual(wuwa, Of("Client-Win64-Shipping", "Wuthering Waves  "));
            Assert.IsNull(Of("Client-Win64-Shipping", "Some other Unreal game"));
            Assert.IsNull(Of("chrome", "Wuthering Waves - YouTube"), "a page about the game is not the game");
            Assert.AreEqual(genshin, Of(null, "Genshin Impact", "GenshinImpact"), "Windows would not open the process");
            Assert.IsNull(Of(null, "Notes", "GenshinImpact"), "processes are listed only for a game's title");
            Assert.IsNull(Of(null, "Genshin Impact"));
        }

        [TestMethod]
        public void TheNewCopyStartsInTheTray_AndWaitsForTheOldOne()
        {
            string[] args = StartupArguments.AfterGameSwitch("StarRail").Split(' ');
            Assert.IsTrue(StartupArguments.IsRestart(args) && StartupArguments.IsTrayStart(args));
            Assert.AreEqual("StarRail", StartupArguments.GameSwitchedTo(args));
            Assert.IsNull(StartupArguments.GameSwitchedTo(new[] { StartupArguments.Tray, StartupArguments.SwitchedGame }));
        }
    }
}
