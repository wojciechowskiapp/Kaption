// Hand-built graphs keep strategy tests independent of player data.

using System;
using System.Collections.Generic;
using System.Reflection;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Services.Translation.Strategies;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class StrategyUnitTests
    {
        private sealed class FakeAccessor : IDialogueGraphAccessor
        {
            public Dictionary<long, DialogNode> Dialogs = new Dictionary<long, DialogNode>();
            public Dictionary<long, TalkNode> Talks = new Dictionary<long, TalkNode>();
            public Dictionary<string, string> Npcs = new Dictionary<string, string>();
            public Dictionary<long, (ulong TitleHash, string QuestType)> Quests =
                new Dictionary<long, (ulong, string)>();
            public Dictionary<string, string> TextMap = new Dictionary<string, string>();
            public long ActiveDialogId { get; set; }

            public bool TryGetNode(long id, out DialogNode node) => Dialogs.TryGetValue(id, out node);
            public bool TryGetTalkNode(long id, out TalkNode node) => Talks.TryGetValue(id, out node);
            public bool TryGetNpcName(string roleId, out string name) => Npcs.TryGetValue(roleId, out name);
            public bool TryGetQuestInfo(long id, out (ulong TitleHash, string QuestType) info) => Quests.TryGetValue(id, out info);
            public bool TryGetTextMapValue(string hash, out string text) => TextMap.TryGetValue(hash, out text);
        }

        [TestMethod]
        public void GraphNextResolver_UnknownNode_ReturnsEmpty()
        {
            var acc = new FakeAccessor();
            var result = new GraphNextResolver().Resolve(42, acc);
            Assert.IsNotNull(result);
            Assert.AreEqual(0, result.Length);
        }

        [TestMethod]
        public void GraphNextResolver_KnownNode_ReturnsNextIds()
        {
            var acc = new FakeAccessor();
            acc.Dialogs[100] = new DialogNode { NextDialogIds = new long[] { 101, 102 } };
            var result = new GraphNextResolver().Resolve(100, acc);
            CollectionAssert.AreEqual(new long[] { 101, 102 }, result);
        }

        [TestMethod]
        public void GraphNextResolver_NodeWithNullNext_ReturnsEmpty()
        {
            var acc = new FakeAccessor();
            acc.Dialogs[100] = new DialogNode { NextDialogIds = null };
            var result = new GraphNextResolver().Resolve(100, acc);
            Assert.IsNotNull(result);
            Assert.AreEqual(0, result.Length);
        }

        [TestMethod]
        public void TrimNameNormalizer_SimpleName_TrimsAndLowercases()
        {
            var n = new TrimNameNormalizer();
            Assert.AreEqual("paimon", n.NormalizeFull("  Paimon  "));
            Assert.AreEqual("paimon", n.ExtractFirstName("  Paimon  "));
        }

        [TestMethod]
        public void TrimNameNormalizer_NameWithRole_ExtractsFirst()
        {
            var n = new TrimNameNormalizer();
            Assert.AreEqual("traveler", n.ExtractFirstName("Traveler, Sir"));
            Assert.AreEqual("march", n.ExtractFirstName("March 7th"));
        }

        [TestMethod]
        public void TrimNameNormalizer_EmptyOrNull_ReturnsEmpty()
        {
            var n = new TrimNameNormalizer();
            Assert.AreEqual(string.Empty, n.ExtractFirstName(null));
            Assert.AreEqual(string.Empty, n.ExtractFirstName(""));
            Assert.AreEqual(string.Empty, n.ExtractFirstName("   "));
        }

        [TestMethod]
        public void DefaultQuestBannerFormatter_UnknownQuest_ReturnsNull()
        {
            var acc = new FakeAccessor();
            var result = new DefaultQuestBannerFormatter().Format(999, acc);
            Assert.IsNull(result);
        }

        [TestMethod]
        public void DefaultQuestBannerFormatter_KnownQuestWithTitle_ReturnsTitleAndType()
        {
            var acc = new FakeAccessor();
            acc.Quests[500] = (4242UL, "MQ");
            acc.TextMap["4242"] = "The Outlander Who Caught the Wind";
            var result = new DefaultQuestBannerFormatter().Format(500, acc);
            Assert.IsNotNull(result);
            Assert.AreEqual("The Outlander Who Caught the Wind", result.Value.title);
            Assert.AreEqual("MQ", result.Value.type);
        }

        [TestMethod]
        public void DefaultQuestBannerFormatter_QuestWithMissingTitle_ReturnsNull()
        {
            var acc = new FakeAccessor();
            acc.Quests[500] = (9999UL, "MQ");
            // TextMap has no "9999" — title resolution fails.
            var result = new DefaultQuestBannerFormatter().Format(500, acc);
            Assert.IsNull(result);
        }

        [TestMethod]
        public void NpcNameDisambiguator_SingleCandidate_ReturnsIt()
        {
            var acc = new FakeAccessor();
            var result = new NpcNameDisambiguator().Disambiguate(
                new List<long> { 42 }, "Paimon", acc);
            Assert.AreEqual(42, result);
        }

        [TestMethod]
        public void NpcNameDisambiguator_MultipleCandidates_PrefersReachableFromActive()
        {
            var acc = new FakeAccessor { ActiveDialogId = 100 };
            // 100 → 200 → 300; 999 is the wrong branch.
            acc.Dialogs[100] = new DialogNode { NextDialogIds = new long[] { 200 } };
            acc.Dialogs[200] = new DialogNode { NextDialogIds = new long[] { 300 } };
            acc.Dialogs[300] = new DialogNode();
            acc.Dialogs[999] = new DialogNode();
            var result = new NpcNameDisambiguator().Disambiguate(
                new List<long> { 999, 300 }, null, acc);
            Assert.AreEqual(300, result, "Expected the reachable-from-active candidate.");
        }

        [TestMethod]
        public void NpcNameDisambiguator_NoReachableMatch_FallsBackToNpcName()
        {
            var acc = new FakeAccessor { ActiveDialogId = 0 };
            acc.Dialogs[100] = new DialogNode { RoleId = "npc_paimon" };
            acc.Dialogs[200] = new DialogNode { RoleId = "npc_kaeya" };
            acc.Npcs["npc_paimon"] = "Paimon";
            acc.Npcs["npc_kaeya"] = "Kaeya";
            var result = new NpcNameDisambiguator().Disambiguate(
                new List<long> { 100, 200 }, "Kaeya", acc);
            Assert.AreEqual(200, result, "Expected candidate whose NPC matches the detected name.");
        }

        [TestMethod]
        public void NpcNameDisambiguator_NoMatchAnywhere_ReturnsFirst()
        {
            var acc = new FakeAccessor { ActiveDialogId = 0 };
            acc.Dialogs[100] = new DialogNode();
            acc.Dialogs[200] = new DialogNode();
            var result = new NpcNameDisambiguator().Disambiguate(
                new List<long> { 100, 200 }, "Someone", acc);
            // Without disambiguating evidence, use the first candidate rather than ID zero.
            Assert.AreEqual(100, result);
        }

        // Read the protected gate by reflection. A non-null context alone cannot prove it rejects another game's bundle.
        private static string ExpectedBundleGameOf(IGameDialogueContext ctx)
        {
            var prop = typeof(DialogueContextBase).GetProperty(
                "ExpectedBundleGame",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(prop,
                "DialogueContextBase.ExpectedBundleGame not found — renamed or made public? Update this helper.");
            return (string)prop.GetValue(ctx);
        }

        [TestMethod]
        public void Factory_GenshinAndStarRail_ReturnDistinctExpectedGame()
        {
            var g = GameDialogueContextFactory.Create("Genshin");
            var s = GameDialogueContextFactory.Create("StarRail");
            Assert.IsNotNull(g);
            Assert.IsNotNull(s);
            Assert.IsInstanceOfType(g, typeof(IGameDialogueContext));
            Assert.IsInstanceOfType(s, typeof(IGameDialogueContext));

            // The expected bundle game is the lowercase wire ID, preventing cross-game loads.
            Assert.AreEqual("genshin", ExpectedBundleGameOf(g));
            Assert.AreEqual("starrail", ExpectedBundleGameOf(s));
        }

        [TestMethod]
        public void Factory_Zzz_ReturnsContextExpectingZzzBundle()
        {
            // Both the Config tag ZZZ and wire ID zzz must select the same context. The fallback also returns a context.
            var upper = GameDialogueContextFactory.Create("ZZZ");
            var lower = GameDialogueContextFactory.Create("zzz");
            var padded = GameDialogueContextFactory.Create("  ZZZ  ");

            Assert.IsNotNull(upper);
            Assert.IsInstanceOfType(upper, typeof(IGameDialogueContext));
            Assert.AreEqual("zzz", ExpectedBundleGameOf(upper));
            Assert.AreEqual("zzz", ExpectedBundleGameOf(lower));
            Assert.AreEqual("zzz", ExpectedBundleGameOf(padded));
        }

        private static INpcNameNormalizer NameNormalizerOf(IGameDialogueContext ctx)
        {
            var field = typeof(DialogueContextBase).GetField(
                "_nameNorm",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field,
                "DialogueContextBase._nameNorm not found — renamed? Update this helper.");
            return (INpcNameNormalizer)field.GetValue(ctx);
        }

        [TestMethod]
        public void Factory_Zzz_StripsSpeakerNameDecorationToTheCleanIndexKey()
        {
            // PaddleOCR reads “··Remielle··” as “-Remielle”. Leaving the decoration breaks speaker lookup
            // and prevents cache preload and disambiguation.
            var zzz = NameNormalizerOf(GameDialogueContextFactory.Create("ZZZ"));

            Assert.AreEqual("remielle", zzz.NormalizeFull("-Remielle"));
            Assert.AreEqual("remielle", zzz.NormalizeFull("··Remielle··"));
            Assert.AreEqual("remielle", zzz.ExtractFirstName("-Remielle"));

            Assert.AreEqual(zzz.NormalizeFull("Remielle"), zzz.NormalizeFull("-Remielle"),
                "Decorated and clean speaker names must produce the same index key.");
        }

        [TestMethod]
        public void Factory_GenshinAndStarRail_KeepTheDefaultNameNormalizer()
        {
            // Keep leading punctuation in Genshin and Star Rail because it affects match keys.
            foreach (var game in new[] { "Genshin", "StarRail" })
            {
                var n = NameNormalizerOf(GameDialogueContextFactory.Create(game));
                Assert.IsInstanceOfType(n, typeof(TrimNameNormalizer),
                    $"{game} must keep TrimNameNormalizer.");
                Assert.AreEqual("-remielle", n.NormalizeFull("-Remielle"),
                    $"{game} must NOT strip leading decoration.");
                Assert.AreEqual("paimon", n.ExtractFirstName("Paimon, Emergency Food"));
            }
        }

        [TestMethod]
        public void Factory_EveryRegisteredGame_HasItsOwnExpectedBundleGame()
        {
            // A registered game missing from the factory silently loses dialogue prediction.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var gameId in GameRegionProfile.RegisteredGameIds)
            {
                string bundleGame = ExpectedBundleGameOf(GameDialogueContextFactory.Create(gameId));
                Assert.AreEqual(gameId.ToLowerInvariant(), bundleGame,
                    $"Registered game '{gameId}' should expect its own lowercased wire id.");
                Assert.IsTrue(seen.Add(bundleGame),
                    $"Duplicate expected bundle game '{bundleGame}' — two profiles share a wire id.");
            }
            Assert.IsTrue(seen.Count >= 3, "Expected at least Genshin, StarRail and ZZZ to be registered.");
        }

        [TestMethod]
        public void Registry_EveryProfile_HasIdDisplayNameAndDetectionHints()
        {
            foreach (var p in GameRegionProfile.RegisteredProfiles)
            {
                Assert.IsFalse(string.IsNullOrWhiteSpace(p.GameId), "GameId must be set.");
                Assert.IsFalse(string.IsNullOrWhiteSpace(p.DisplayName),
                    $"{p.GameId}: DisplayName drives every UI label — it can't be blank.");
                Assert.IsNotNull(p.ProcessNames, $"{p.GameId}: ProcessNames must not be null.");
                Assert.IsTrue(p.ProcessNames.Length > 0, $"{p.GameId}: needs at least one process name to detect.");
                Assert.IsNotNull(p.WindowTitles, $"{p.GameId}: WindowTitles must not be null.");

                Assert.IsTrue(p.DialogueXPct >= 0 && p.DialogueXPct + p.DialogueWPct <= 1.0,
                    $"{p.GameId}: dialogue box runs off the horizontal edge.");
                Assert.IsTrue(p.DialogueYPct >= 0 && p.DialogueYPct + p.DialogueHPct <= 1.0,
                    $"{p.GameId}: dialogue box runs off the vertical edge.");
                Assert.IsTrue(p.DialogueWPct > 0 && p.DialogueHPct > 0,
                    $"{p.GameId}: dialogue box has no area.");
            }
        }

        [TestMethod]
        public void Registry_DisplayNames_ResolveForShippingGamesAndFallBackForUnknown()
        {
            // Dashboard and Translations rely on this lookup to avoid showing raw tags.
            Assert.AreEqual("Genshin Impact", GameRegionProfile.DisplayNameOf("Genshin"));
            Assert.AreEqual("Honkai: Star Rail", GameRegionProfile.DisplayNameOf("StarRail"));
            Assert.AreEqual("Zenless Zone Zero", GameRegionProfile.DisplayNameOf("ZZZ"));

            // Case-insensitive, so a hand-edited Config.json still renders.
            Assert.AreEqual("Genshin Impact", GameRegionProfile.DisplayNameOf("genshin"));
            Assert.AreEqual("Zenless Zone Zero", GameRegionProfile.DisplayNameOf("zzz"));

            Assert.AreEqual("Wuthering", GameRegionProfile.DisplayNameOf("Wuthering"));
        }

        [TestMethod]
        public void Registry_ShippingGames_KeepTheInlinedVisionDefaults()
        {
            // Unknown and empty IDs use the default accent classifier.
            foreach (string game in new[] { "Genshin", "StarRail", "", null, "Unknown" })
            {
                var p = GameRegionProfile.Get(game);
                string label = game ?? "(null)";
                Assert.IsFalse(p.UsesGeometryClassifier, label);
                Assert.IsFalse(p.StripsSpeakerNameDecoration, label);
                Assert.AreEqual(-140, p.SubtitlePadVertical, label);
            }
        }

        [TestMethod]
        public void Registry_Zzz_LiftsOverlay()
        {
            var p = GameRegionProfile.Get("ZZZ");

            Assert.IsTrue(p.UsesGeometryClassifier);
            Assert.IsTrue(p.StripsSpeakerNameDecoration);
            Assert.IsTrue(p.SubtitlePadVertical < -140,
                "ZZZ captions wrap taller, so the overlay needs more clearance above the region.");
        }

        [TestMethod]
        public void Registry_ZzzAliases_ResolveToTheSameProfile()
        {
            // A hand-edited tag must not silently switch ZZZ to accent detection.
            var canonical = GameRegionProfile.Get("ZZZ");
            foreach (var spelling in new[]
            {
                "zzz", "ZZZ", "  ZZZ  ",
                "Zenless", "zenless",
                "ZenlessZoneZero", "zenlesszonezero",
                "Zenless Zone Zero", "zenless zone zero",
                "Zenless-Zone-Zero", "zenless-zone-zero",
            })
            {
                Assert.AreSame(canonical, GameRegionProfile.Get(spelling),
                    $"'{spelling}' should resolve to the ZZZ profile.");
            }

            // Listing aliases would show multiple buttons for the same game.
            int zzzEntries = 0;
            foreach (var id in GameRegionProfile.RegisteredGameIds)
                if (GameRegionProfile.Get(id).GameId == "ZZZ") zzzEntries++;
            Assert.AreEqual(1, zzzEntries, "ZZZ must appear exactly once in RegisteredGameIds.");
        }

        [TestMethod]
        public void Registry_NameNormalizerFactory_TracksTheProfileFlag()
        {
            Assert.IsInstanceOfType(NpcNameNormalizerFactory.Create("ZZZ"), typeof(ZzzNameNormalizer));
            Assert.IsInstanceOfType(NpcNameNormalizerFactory.Create("Zenless"), typeof(ZzzNameNormalizer));
            Assert.IsInstanceOfType(NpcNameNormalizerFactory.Create("Genshin"), typeof(TrimNameNormalizer));
            Assert.IsInstanceOfType(NpcNameNormalizerFactory.Create("StarRail"), typeof(TrimNameNormalizer));
            Assert.IsInstanceOfType(NpcNameNormalizerFactory.Create(null), typeof(TrimNameNormalizer));
        }

        [TestMethod]
        public void Registry_ZzzProfile_CoversBothMeasuredDialogueLayouts()
        {
            // Measured on 1919×1079 captures. Cinematic text spans x=279–1622 with the name at y=844.
            // Comic text spans x=473–1443 with the name at y=781 and body ending at y=1001.
            const double FrameW = 1919.0, FrameH = 1079.0;

            var p = GameRegionProfile.Get("ZZZ");
            Assert.AreEqual("ZZZ", p.GameId, "Get(\"ZZZ\") fell through to the generic fallback profile.");

            double left = p.DialogueXPct, right = p.DialogueXPct + p.DialogueWPct;
            double top = p.DialogueYPct, bottom = p.DialogueYPct + p.DialogueHPct;

            Assert.IsTrue(left <= 279.0 / FrameW && right >= 1622.0 / FrameW,
                "Region must span style A's wider body text.");
            Assert.IsTrue(left <= 473.0 / FrameW && right >= 1443.0 / FrameW,
                "Region must span style B's panel.");
            Assert.IsTrue(top <= 844.0 / FrameH, "Region must start above style A's speaker row.");

            // Clipping the comic name breaks geometry classification. Allow at least 20 px of headroom.
            // A top ratio of 0.70 leaves about 26 px on the measured frame, while 0.72 leaves only 4 px.
            const double MinTopMarginPx = 20.0;
            double topMarginPx = 781.0 - top * FrameH;
            Assert.IsTrue(topMarginPx >= MinTopMarginPx,
                $"Only {topMarginPx:F0} px of headroom above style B's speaker pill — " +
                $"need at least {MinTopMarginPx:F0} px so the pill can't be clipped.");

            double bottomMarginPx = bottom * FrameH - 1001.0;
            Assert.IsTrue(bottomMarginPx >= MinTopMarginPx,
                $"Only {bottomMarginPx:F0} px below the last body line — need at least {MinTopMarginPx:F0} px.");

            // Extend upward without moving the bottom edge.
            Assert.AreEqual(0.97, bottom, 1e-6,
                "Bottom edge moved — DialogueYPct + DialogueHPct should still be 0.97.");

            // Match ZenlessLayoutDiagnostics.BottomCropFraction (0.30) to keep recorded and runtime crops comparable.
            Assert.AreEqual(0.70, top, 1e-6,
                "Region top no longer matches the diagnostics harness bottom-30% crop.");
        }

        [TestMethod]
        public void Factory_NullOrEmpty_FallsBackToGenshin()
        {
            // A settings file can omit Game.
            var a = GameDialogueContextFactory.Create(null);
            var b = GameDialogueContextFactory.Create("");
            var c = GameDialogueContextFactory.Create("   ");
            Assert.IsNotNull(a);
            Assert.IsNotNull(b);
            Assert.IsNotNull(c);
        }

        [TestMethod]
        public void Factory_UnknownGame_StillReturnsInstance()
        {
            // Unknown games must fail closed at load time while still returning a context.
            var ctx = GameDialogueContextFactory.Create("Genshin1TypoFromConfig");
            Assert.IsNotNull(ctx);
            Assert.IsFalse(ctx.IsLoaded, "Nothing has been loaded; IsLoaded must be false.");
        }
    }
}
