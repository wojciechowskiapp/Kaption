// ZZZ dialogue hashes exist only in the bundle's numeric textmap_en section. Installation can succeed
// without it while every dialogue lookup silently fails.

using System;
using System.Collections.Generic;
using System.IO;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Security;
using GI_Subtitles.Services.Translation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GI_Test
{
    [TestClass]
    public class ZenlessBundleTextMapTests
    {
        // Synthetic hashes exceed plausible array indices but stay below the builder's 2^53 ceiling.
        private const ulong Hash1 = 4242424242UL;
        private const ulong Hash2 = 7373737373UL;
        private const long Node1 = 6001;
        private const long Node2 = 6002;
        private const string Line1 = "Good morning, Wise. Did you sleep well?";
        private const string Line2 = "Another day, another Hollow to clear.";

        private string _game;
        private string _gameDir;
        private string _bundlePath;
        private FileProtectionHelper _protector;

        [TestInitialize]
        public void Setup()
        {
            _game = "ZzzBundleTest_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            _gameDir = GameDataPaths.GameDir(_game);
            Directory.CreateDirectory(_gameDir);
            _bundlePath = Path.Combine(Path.GetTempPath(),
                "zzz-bundle-" + Guid.NewGuid().ToString("N") + ".json");
            _protector = new FileProtectionHelper(TestProtection.Create());
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { if (File.Exists(_bundlePath)) File.Delete(_bundlePath); } catch { }
            try { if (Directory.Exists(_gameDir)) Directory.Delete(_gameDir, true); } catch { }
        }

        // The two-node fixture follows the ZZZ builder's layout. Only textmap_en maps its synthetic hashes to English.
        private static JsonObject BuildBundle(string game, bool withTextMapEn)
        {
            var bundle = new JsonObject
            {
                ["bundle_version"] = 2,
                ["dialog_graph"] = new JsonObject
                {
                    [Node1.ToString()] = new JsonObject
                    {
                        ["h"] = Hash1,
                        ["nh"] = 0,
                        ["n"] = new JsonArray(Node2),
                        ["rt"] = "TALK",
                    },
                    [Node2.ToString()] = new JsonObject
                    {
                        ["h"] = Hash2,
                        ["nh"] = 0,
                        ["n"] = new JsonArray(),
                        ["rt"] = "TALK",
                    },
                },
                ["hash_to_dialogs"] = new JsonObject
                {
                    [Hash1.ToString()] = new JsonArray(Node1),
                    [Hash2.ToString()] = new JsonArray(Node2),
                },
                ["npc_names"] = new JsonObject(),
                ["talk_index"] = new JsonObject(),
                ["quest_info"] = new JsonObject(),
            };

            if (withTextMapEn)
            {
                bundle["textmap_en"] = new JsonObject
                {
                    [Hash1.ToString()] = Line1,
                    [Hash2.ToString()] = Line2,
                };
            }

            // The builder writes extension last, so the game identity is unknown while textmap_en streams past.
            bundle["extension"] = new JsonObject
            {
                ["game"] = game,
                ["game_version"] = "3.1",
            };
            return bundle;
        }

        private void WriteBundle(JsonObject bundle)
        {
            File.WriteAllText(_bundlePath, bundle.ToJsonString());
        }

        private string TextMapEnPath => GameDataPaths.TextMapJson(_game, "EN");

        [TestMethod]
        public void BundleWithTextMapEn_ResolvesDialogueLineEndToEnd()
        {
            WriteBundle(BuildBundle(_game, withTextMapEn: true));

            var install = GamedataSyncService.InstallBundleFromFile(_bundlePath, _game, _protector);

            Assert.IsTrue(install.Success, $"install failed: {install.Message}");
            Assert.IsTrue(install.TextMapEnInstalled,
                "bundle carried textmap_en, so the install must report it wrote TextMapEN.json");
            Assert.IsTrue(File.Exists(TextMapEnPath),
                $"TextMapEN.json missing at {TextMapEnPath} — the bundle's textmap_en section went nowhere");

            var engine = new NormalizedDialogueContext(_game);
            engine.Load(_gameDir, TextMapEnPath, progress: null, protectionHelper: _protector);
            Assert.IsTrue(engine.IsLoaded, "engine refused to prepare — check BundleMeta");

            // Reverse lookup proves that dialog_graph.h joined to the installed TextMapEN.json.
            Assert.AreEqual(Node1, engine.FindNodeByText(Line1),
                "dialog_graph.h did not resolve through the bundle-supplied TextMapEN");
            Assert.AreEqual(Node2, engine.FindNodeByText(Line2));

            var dict = new Dictionary<string, string> { { Line1, "PL 1" }, { Line2, "PL 2" } };
            engine.OnTextMatched(Line1, detectedNpcName: null, translationDict: dict);

            Assert.IsTrue(engine.HasSingleChainPrediction,
                "a two-node chain must predict its second line after the first is matched");
            var pred = engine.GetSingleChainPrediction();
            Assert.IsNotNull(pred);
            Assert.AreEqual(Line2, pred.Value.EnText);
            Assert.AreEqual("PL 2", pred.Value.Translation);
        }

        // Omitting textmap_en isolates a successful install with no usable dialogue.
        [TestMethod]
        public void BundleWithoutTextMapEn_InstallsButResolvesNothing()
        {
            WriteBundle(BuildBundle(_game, withTextMapEn: false));

            var install = GamedataSyncService.InstallBundleFromFile(_bundlePath, _game, _protector);

            Assert.IsTrue(install.Success, "a bundle without textmap_en is still a valid install");
            Assert.IsFalse(install.TextMapEnInstalled);
            Assert.IsFalse(File.Exists(TextMapEnPath),
                "nothing may invent a TextMapEN.json the bundle did not carry");

            var engine = new NormalizedDialogueContext(_game);
            engine.Load(_gameDir, TextMapEnPath, progress: null, protectionHelper: _protector);
            engine.ForceLoadForTests();

            // 0 is FindNodeByText's "no such node" sentinel.
            Assert.AreEqual(0L, engine.FindNodeByText(Line1),
                "without a TextMap there is nothing to resolve — if this ever passes, " +
                "the id space stopped being synthetic and this whole design needs revisiting");
        }

        // Genshin and Star Rail bundles without this section must preserve the mirrored TextMapEN.json.
        [TestMethod]
        public void BundleWithoutTextMapEn_LeavesMirrorSourcedTextMapAlone()
        {
            const string mirrorContent = "{\"1\":\"mirror-sourced line\"}";
            File.WriteAllText(TextMapEnPath, mirrorContent);
            File.WriteAllText(GameDataPaths.TextMapMetaJson(_game, "EN"), "{\"etag\":\"W/\\\"abc\\\"\"}");

            WriteBundle(BuildBundle(_game, withTextMapEn: false));
            var install = GamedataSyncService.InstallBundleFromFile(_bundlePath, _game, _protector);

            Assert.IsTrue(install.Success);
            Assert.IsFalse(install.TextMapEnInstalled);
            Assert.AreEqual(mirrorContent, File.ReadAllText(TextMapEnPath),
                "a bundle that carries no TextMap must not touch the mirror's copy");
            Assert.IsTrue(File.Exists(GameDataPaths.TextMapMetaJson(_game, "EN")),
                "the conditional-GET sidecar belongs to the mirror path and must survive");
        }

        // A stale ETag could make a conditional GET accept bytes from a different file.
        [TestMethod]
        public void BundleWithTextMapEn_ReplacesFileAndClearsStaleSidecar()
        {
            File.WriteAllText(TextMapEnPath, "{\"1\":\"stale\"}");
            File.WriteAllText(GameDataPaths.TextMapMetaJson(_game, "EN"), "{\"etag\":\"W/\\\"stale\\\"\"}");

            WriteBundle(BuildBundle(_game, withTextMapEn: true));
            var install = GamedataSyncService.InstallBundleFromFile(_bundlePath, _game, _protector);

            Assert.IsTrue(install.Success);
            Assert.IsTrue(install.TextMapEnInstalled);

            var written = JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(TextMapEnPath));
            Assert.AreEqual(2, written.Count);
            Assert.AreEqual(Line1, written[Hash1.ToString()]);
            Assert.IsFalse(File.Exists(GameDataPaths.TextMapMetaJson(_game, "EN")),
                "stale ETag sidecar must go with the file it described");
        }

        // LoadCore opens TextMapEN.json directly. Encrypting it would silently break every hash lookup.
        [TestMethod]
        public void BundleTextMapEn_IsWrittenAsPlaintextNotGisub()
        {
            WriteBundle(BuildBundle(_game, withTextMapEn: true));
            GamedataSyncService.InstallBundleFromFile(_bundlePath, _game, _protector);

            Assert.IsTrue(File.Exists(TextMapEnPath));
            Assert.IsFalse(File.Exists(Path.Combine(_gameDir, "TextMapEN.gisub")),
                "TextMapEN must not be encrypted — LoadCore cannot read a .gisub for this path");

            string raw = File.ReadAllText(TextMapEnPath);
            StringAssert.StartsWith(raw, "{", "expected plaintext JSON on disk");
            StringAssert.Contains(raw, Line1);
        }

        // Stage the file until extension.game is known so a rejected bundle cannot overwrite another game's map.
        [TestMethod]
        public void BundleForWrongGame_IsRejectedWithoutWritingTextMapEn()
        {
            WriteBundle(BuildBundle("some-other-game", withTextMapEn: true));

            var install = GamedataSyncService.InstallBundleFromFile(_bundlePath, _game, _protector);

            Assert.IsFalse(install.Success, "cross-game bundle must be refused");
            Assert.IsFalse(install.TextMapEnInstalled);
            Assert.IsFalse(File.Exists(TextMapEnPath),
                "a rejected bundle must not leave its TextMap behind");
            Assert.IsFalse(File.Exists(Path.Combine(_gameDir, "TextMapEN.json.bundle.tmp")),
                "the staging file must be cleaned up on the rejection path");
            Assert.IsFalse(_protector.FileExists(GameDataPaths.DialogGraphJson(_game)),
                "no section may be written for a rejected bundle");
        }

        // Date-like dialogue such as “2024-01-02” is a literal match key. Date conversion changes it.
        [TestMethod]
        public void BundleTextMapEn_PreservesDateLikeStringsVerbatim()
        {
            const string dateLike = "1997-06-11T00:00:00";
            var bundle = BuildBundle(_game, withTextMapEn: true);
            bundle["textmap_en"]["999"] = dateLike;
            WriteBundle(bundle);

            GamedataSyncService.InstallBundleFromFile(_bundlePath, _game, _protector);

            var written = JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(TextMapEnPath));
            Assert.AreEqual(dateLike, written["999"],
                "date-shaped dialogue must survive the split byte-for-byte");
        }

        // ZenlessData mirrors 13 languages using incompatible string keys. Only bundle sync may write ZZZ's TextMapEN.json.
        // Defer the bootstrap check until that sync finishes.
        [TestMethod]
        [DataRow("EN")]
        [DataRow("CHS")]
        [DataRow("JP")]
        [DataRow("KR")]
        [DataRow("DE")]
        [DataRow("PL")]
        public void IsUpstreamMirrored_IsFalseForEveryZzzLanguage(string lang)
        {
            Assert.IsFalse(GameDataUpdateService.IsUpstreamMirrored("zzz", lang),
                $"ZZZ/{lang} must not be treated as mirror-sourced");
            Assert.IsFalse(GameDataUpdateService.IsUpstreamMirrored("ZZZ", lang),
                "the check is case-insensitive on the game id");

            var (url, source) = GameDataUpdateService.ResolveUpstream("zzz", lang);
            Assert.IsNull(url, $"ZZZ/{lang} must resolve to no upstream URL (got {url})");
            Assert.IsNull(source);
        }

        [TestMethod]
        public void IsUpstreamMirrored_StillTrueForGenshinAndStarRail()
        {
            Assert.IsTrue(GameDataUpdateService.IsUpstreamMirrored("genshin", "EN"));
            Assert.IsTrue(GameDataUpdateService.IsUpstreamMirrored("starrail", "EN"));
            Assert.IsFalse(GameDataUpdateService.IsUpstreamMirrored("genshin", "PL"),
                "Polish is Kaption-exclusive on every game");

            StringAssert.Contains(
                GameDataUpdateService.ResolveUpstream("genshin", "EN").url,
                "animegamedata2");
            StringAssert.Contains(
                GameDataUpdateService.ResolveUpstream("starrail", "EN").url,
                "turnbasedgamedata");
        }
    }
}
