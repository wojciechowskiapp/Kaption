// A release can change between startup syncs.
// Request the installed pack's pair ID when known and omit it otherwise.

using System.Collections.Generic;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Translation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class GamedataPairRequestTests
    {
        [TestMethod]
        public void Url_WithoutPair_IsUnchanged()
        {
            Assert.AreEqual("/api/license/gamedata?game=starrail",
                KaptionApiClient.BuildGamedataListUrl("starrail", null));
            Assert.AreEqual("/api/license/gamedata?game=starrail",
                KaptionApiClient.BuildGamedataListUrl("starrail", "  "));
        }

        [TestMethod]
        public void Url_WithPair_AppendsEscapedId()
        {
            Assert.AreEqual("/api/license/gamedata?game=zzz&pair=rel_zzz_3.3.0-r1",
                KaptionApiClient.BuildGamedataListUrl("zzz", "rel_zzz_3.3.0-r1"));
            Assert.AreEqual("/api/license/gamedata?game=genshin&pair=a%26b%3Dc",
                KaptionApiClient.BuildGamedataListUrl("genshin", "a&b=c"));
        }

        private static Dictionary<string, DictionarySyncService.ManifestEntry> Manifest() =>
            new Dictionary<string, DictionarySyncService.ManifestEntry>
            {
                ["starrail/pl"] = new DictionarySyncService.ManifestEntry
                {
                    Game = "starrail", Language = "pl", Version = "4.6.0-r2", FileVersionId = "rel_starrail_460_r2",
                },
                ["zzz/pl"] = new DictionarySyncService.ManifestEntry
                {
                    Game = "zzz", Language = "pl", Version = "3.1", FileVersionId = "",
                },
            };

        [TestMethod]
        public void InstalledPack_IsFoundForConfigTagCasing()
        {
            // Config preserves casing while manifest keys use lowercase server IDs.
            Assert.AreEqual("rel_starrail_460_r2",
                DictionarySyncService.FindFileVersionId(Manifest(), "StarRail", "PL"));
        }

        [TestMethod]
        public void NoInstalledPack_MeansNoPair()
        {
            Assert.IsNull(DictionarySyncService.FindFileVersionId(Manifest(), "Genshin", "pl"), "no entry");
            Assert.IsNull(DictionarySyncService.FindFileVersionId(Manifest(), "ZZZ", "pl"), "blank id");
            Assert.IsNull(DictionarySyncService.FindFileVersionId(Manifest(), "StarRail", "it"), "other language");
            Assert.IsNull(DictionarySyncService.FindFileVersionId(null, "StarRail", "pl"));
            Assert.IsNull(DictionarySyncService.FindFileVersionId(Manifest(), "", "pl"));
        }
    }
}
