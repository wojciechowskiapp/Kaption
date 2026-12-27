using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using GI_Subtitles.Services.Cards;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Today;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using AppConfig = GI_Subtitles.Core.Config.Config;

namespace GI_Test
{
    /// <summary>
    /// The player's UID: "Usuń UID i dane" leaves neither it nor what was read with it on the disk, the build card and
    /// the farm card share one, and it says which server's day counts. Every UID here is invented.
    /// </summary>
    [TestClass]
    [DoNotParallelize] // the UIDs and the server are Config keys, the showcase one file
    public class PlayerUidTests
    {
        private const string Typed = "700000011", Read = "700000012", StarRail = "800000013";
        private static string Bad => AppConfig.SettingsFilePath + ".bad";
        private static string Unrestored => AppConfig.SettingsFilePath + ".unrestored-20261223000000000-0a1b2c3d";

        [TestInitialize]
        [TestCleanup]
        public void Clear()
        {
            BuildCardMemory.ForgetAll();
            foreach (string key in new[] { FarmCardSettings.RegionKey, "ApiUrl" }) AppConfig.Remove(key);
            Directory.CreateDirectory(FarmTodayData.Dir);
            foreach (string file in new[] { Bad, Unrestored, FarmTodayData.ShowcaseFile, FarmTodayData.ShowcaseFile + ".part" }) File.Delete(file);
        }

        private static void AssertNotOnTheDisk(params string[] uids)
        {
            foreach (string file in Directory.EnumerateFiles(TestEnvironment.ConfigDir, "*", SearchOption.AllDirectories))
            {
                string text = File.ReadAllText(file);
                foreach (string uid in uids) Assert.IsFalse(text.Contains(uid), $"{Path.GetFileName(file)} still holds the UID");
            }
        }

        [TestMethod]
        public void Removing_LeavesNoUidAndNoShowcaseOnTheDisk()
        {
            // As a player of an older version has it: one UID typed for the farm card, another read for the build card.
            AppConfig.Set("ShowcaseUid_Genshin", Typed);
            AppConfig.Set("BuildCard.Uid.Genshin", Read);
            AppConfig.Set("BuildCard.Uid.StarRail", StarRail);
            Directory.CreateDirectory(FarmTodayData.Dir);
            File.WriteAllText(FarmTodayData.ShowcaseFile, $"{{\"uid\":\"{Typed}\"}}");
            File.WriteAllText(FarmTodayData.ShowcaseFile + ".part", $"{{\"uid\":\"{Typed}\"}}");
            // A damaged settings file, cut in the middle of the UID's line, and a save that never finished.
            File.WriteAllText(Bad, $"{{\n  \"Scale\": 1.25,\n  \"BuildCard.Uid.Genshin\": \"{Read}\",\n  \"ShowcaseUid_Genshin\": \"{Typed}");
            File.WriteAllText(Unrestored, $"{{\"ShowcaseUid_Genshin\":\"{Typed}\",\"Game\":\"Genshin\"}}");

            Assert.IsTrue(FarmTodayData.ForgetPlayer());

            AssertNotOnTheDisk(Typed, Read);
            Assert.IsNull(FarmCardSettings.Uid ?? FarmCardSettings.SuggestedUid, "the field is empty when the page opens again");
            Assert.AreEqual(StarRail, BuildCardMemory.Recall("StarRail"), "another game's UID stays");
            StringAssert.Contains(File.ReadAllText(Bad), "\"Scale\": 1.25", "the rest of the kept copy stays");

            Assert.AreEqual(1, BuildCardMemory.ForgetAll());
            AssertNotOnTheDisk(StarRail);
        }

        [TestMethod]
        public async Task Removing_WhileTheShowcaseIsBeingRead_DoesNotBringItBack()
        {
            var port = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            port.Start();
            string api = $"http://localhost:{((IPEndPoint)port.LocalEndpoint).Port}";
            port.Stop();
            using var server = new HttpListener { Prefixes = { api + "/" } };
            server.Start();
            AppConfig.Set("ApiUrl", api);
            Assert.IsTrue(FarmCardSettings.SaveUid(Typed));
            var now = DateTimeOffset.UtcNow;
            var read = FarmTodayData.ShowcaseAsync(Typed, ServerDay.At(now, FarmServer.Europe), FarmServer.Europe);
            var asked = await server.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(15));

            Assert.IsTrue(FarmTodayData.ForgetPlayer());
            byte[] answer = "{\"game\":\"genshin\",\"characters\":[]}"u8.ToArray();
            await asked.Response.OutputStream.WriteAsync(answer);
            asked.Response.Close();
            await read;

            Assert.IsFalse(File.Exists(FarmTodayData.ShowcaseFile), "the late answer was saved after the removal");
            AssertNotOnTheDisk(Typed);
        }

        [TestMethod]
        public void Removing_WhileConfigJsonIsHeld_SaysSo_AndTheNextTryRemovesIt()
        {
            Assert.IsTrue(FarmCardSettings.SaveUid(Typed));
            using (new FileStream(AppConfig.SettingsFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                Assert.IsFalse(FarmTodayData.ForgetPlayer());
                Assert.IsTrue(FarmTodayData.HasLeftovers, "the button stays on for the next try");
                BuildCardMemory.ForgetAll(out bool gone);
                Assert.IsFalse(gone, "Zapomnij UID does not say it is forgotten either");
            }
            StringAssert.Contains(File.ReadAllText(AppConfig.SettingsFilePath), Typed, "the file really was held");
            RenderTestKit.RunSta(() =>
            {
                var line = new System.Windows.Controls.TextBlock();
                var button = new System.Windows.Controls.Button();
                // Nothing is remembered any more, and Start used to say "No UID saved" with the button off.
                GI_Subtitles.Views.SettingsWindow.ApplyBuildCardMemoryTo(name => name == "BuildCardMemoryText" ? line : button,
                    BuildCardMemory.All(), (key, _) => key, System.Globalization.CultureInfo.InvariantCulture, BuildCardMemory.RemovalOwed);
                Assert.AreEqual(("FarmBlock_ForgetFailed", true), (line.Text, button.IsEnabled));
            });

            // One kept copy another program holds does not keep the UID in the next one.
            string held = AppConfig.SettingsFilePath + ".1.bad", free = AppConfig.SettingsFilePath + ".2.bad";
            foreach (string copy in new[] { held, free }) File.WriteAllText(copy, $$"""{"BuildCard.Uid.Genshin":"{{Typed}}"}""");
            try
            {
                using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
                    Assert.IsFalse(FarmTodayData.ForgetPlayer());
                Assert.IsFalse(File.ReadAllText(free).Contains(Typed), "the readable copy still has the UID");

                BuildCardMemory.ForgetAll(out bool all);
                Assert.IsTrue(all);
                AssertNotOnTheDisk(Typed);
                Assert.IsFalse(FarmTodayData.HasLeftovers || BuildCardMemory.RemovalOwed);
            }
            finally
            {
                File.Delete(held);
                File.Delete(free);
            }
        }

        [TestMethod]
        public void TheSavedUid_IsTheBuildCardsToo_AndForgettingItForgetsBoth()
        {
            Assert.IsTrue(BuildCardMemory.Remember("Genshin", Read));
            Assert.IsNull(FarmCardSettings.Uid, "a UID read off the screen is only offered, never used without a click");
            Assert.IsTrue(FarmCardSettings.SaveUid(Typed));
            Assert.AreEqual(Typed, BuildCardMemory.Recall("Genshin"), "the typed one wins");
            AssertNotOnTheDisk(Read);

            Assert.AreEqual(1, BuildCardMemory.ForgetAll());
            Assert.IsNull(FarmCardSettings.Uid);
            AssertNotOnTheDisk(Typed);
        }

        [TestMethod]
        [DataRow("Genshin", "600000011", "america")]
        [DataRow("Genshin", "700000011", "europe")]
        [DataRow("Genshin", "800000011", "asia")]
        [DataRow("Genshin", "1800000011", "asia")]
        [DataRow("Genshin", "900000011", "asia")] // TW, HK, MO: Asia's clock
        [DataRow("Genshin", "100000011", null)] // the Chinese servers are not Kaption's
        [DataRow("StarRail", "600000011", "america")]
        [DataRow("ZZZ", "1000000011", "america")]
        [DataRow("ZZZ", "1300000011", "asia")]
        [DataRow("ZZZ", "1500000011", "europe")]
        [DataRow("ZZZ", "1700000011", "asia")]
        public void WithNoServerChosen_TheUidSaysWhich(string game, string uid, string server)
        {
            Assert.IsTrue(BuildCardMemory.Remember(game, uid));
            Assert.AreEqual(server, TodayCardSettings.ServerId);
        }

        [TestMethod]
        public void AmericaAndAsia_GetTheirOwnDaysBooks_AndAChosenServerStays()
        {
            // Monday 06:00 UTC: 01:00 in America, still Sunday's game day. Sunday 21:00 UTC: 05:00 in Asia, already Monday's.
            var mondayMorning = new DateTimeOffset(2026, 11, 16, 6, 0, 0, TimeSpan.Zero);
            var sundayEvening = new DateTimeOffset(2026, 11, 15, 21, 0, 0, TimeSpan.Zero);
            GameManifest genshin = GameRegistry.Current.FindByWireId("genshin");

            Assert.IsTrue(FarmCardSettings.SaveUid("600000011"));
            Assert.AreEqual(DayOfWeek.Sunday, ServerDay.At(mondayMorning, FarmCardSettings.Region).Weekday);
            Assert.AreEqual("2026-11-15", TodayCardRequest.Capture(genshin, mondayMorning).DayKey);

            Assert.IsTrue(FarmCardSettings.SaveUid("800000011"));
            Assert.AreEqual(DayOfWeek.Monday, ServerDay.At(sundayEvening, FarmCardSettings.Region).Weekday);

            FarmCardSettings.Region = FarmServer.Europe;
            Assert.AreEqual(DayOfWeek.Sunday, ServerDay.At(sundayEvening, FarmCardSettings.Region).Weekday, "the player's own choice wins");
        }
    }
}
