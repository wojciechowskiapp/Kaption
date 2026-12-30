using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Models;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.OCR;
using GI_Subtitles.Services.Security;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Services.QuickTranslate;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // Keep the running dictionary, matcher and context available until all three can swap between ticks.
    [TestClass]
    public class TranslationReloadTests
    {
        private const string RootLine = "Lets head down to the harbor";
        private const string BranchA = "The wind is picking up and the ships are leaving early";
        private const string BranchB = "The wind is picking up but I would rather stay here";
        private const string Npc = "Katheryne";

        private string _game;
        private string _graphDir;
        private IFileProtectionService _protection;
        private FileProtectionHelper _helper;

        [TestInitialize]
        public void Setup()
        {
            _game = "ReloadTest_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            _graphDir = Path.Combine(Path.GetTempPath(), "TranslationReloadTests_" + Guid.NewGuid().ToString("N"));
            _protection = TestProtection.Create();
            _helper = new FileProtectionHelper(_protection);
            GameDataPaths.EnsureGameDir(_game);
            // The input TextMap only has to exist: a pre-merged pack carries its own English keys.
            File.WriteAllText(GameDataPaths.TextMapJson(_game, "EN"), "{\"1\":\"x\"}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { if (Directory.Exists(GameDataPaths.GameDir(_game))) Directory.Delete(GameDataPaths.GameDir(_game), true); } catch { }
            try { if (Directory.Exists(_graphDir)) Directory.Delete(_graphDir, true); } catch { }
        }

        /// <summary>What the server's sync leaves behind: the new pack, and the caches of the old one removed.</summary>
        private void InstallPack(string a, string b)
        {
            var pack = new Dictionary<string, string> { [RootLine] = "Chodźmy do portu", [BranchA] = a, [BranchB] = b };
            _helper.SaveDictionary(pack, GameDataPaths.TextMapJson(_game, "PL"), "PL");
            GameDataUpdateService.InvalidateDownstreamCaches(GameDataPaths.GameDir(_game), "PL", preserveTargetGisub: true);
        }

        private TranslationStackRequest Request(bool live = true, LocalSubtitlePair local = null) => new()
        {
            Game = local?.Game ?? _game,
            LocalPair = local,
            InputLanguage = "EN",
            OutputLanguage = "PL",
            UserName = "Traveler",
            Live = live,
            ProtectionHelper = _helper,
            ProtectionService = _protection,
            GameDirectory = GameDataPaths.GameDir(local?.Game ?? _game),
        };

        // The four-node fixture fills its hot cache from the active pack.
        private NormalizedDialogueContext LoadContext(Dictionary<string, string> running)
        {
            Directory.CreateDirectory(_graphDir);
            File.WriteAllText(Path.Combine(_graphDir, "DialogGraph.json"),
                "{\"1\":{\"h\":1,\"nh\":0,\"n\":[2,3],\"rt\":\"NPC\",\"ri\":\"npc-a\"}," +
                "\"2\":{\"h\":2,\"nh\":0,\"n\":[],\"rt\":\"NPC\",\"ri\":\"npc-a\"}," +
                "\"3\":{\"h\":3,\"nh\":0,\"n\":[],\"rt\":\"NPC\",\"ri\":\"npc-a\"}}");
            File.WriteAllText(Path.Combine(_graphDir, "TextMapEN.json"),
                $"{{\"1\":\"{RootLine}\",\"2\":\"{BranchA}\",\"3\":\"{BranchB}\"}}");
            var engine = new NormalizedDialogueContext();
            engine.Load(_graphDir, Path.Combine(_graphDir, "TextMapEN.json"));
            engine.SetCurrentDialog(1, running);
            return engine;
        }

        [TestMethod]
        public void Build_ReadsThePackIntoADictionaryAndAMatcher()
        {
            InstallPack("Wiatr się wzmaga i statki odpływają", "Wiatr się wzmaga, ale wolę zostać");

            var stack = TranslationStackBuilder.Build(Request());
            var matcher = stack.Matcher;

            Assert.AreEqual(3, stack.Dictionary.Count);
            var resolved = new SubtitleResolver().Resolve(BranchA, "", null, matcher, stack.Dictionary);
            Assert.AreEqual("Wiatr się wzmaga i statki odpływają", resolved.Content);
        }

        [TestMethod, DoNotParallelize]
        public void LocalPair_UsesInstalledEnglish_ChangesThePaintedLineWithoutOverwritingThePack()
        {
            string data = GameDataPaths.TestRoot;
            string game = _game;
            try
            {
                string folder = Directory.CreateDirectory(_graphDir).FullName;
                GameDataPaths.TestRoot = Path.Combine(folder, "data");
                _game = "Genshin";
                GameDataPaths.EnsureGameDir(_game);
                string english = GameDataPaths.TextMapJson(_game, "EN");
                File.WriteAllText(english, $$"""{"1":"{{RootLine}}","2":"{{BranchA}}","3":"{{BranchB}}","4":"{{BranchB}}!"}""");
                InstallPack("Poprzednie napisy", "Druga gałąź");
                var regular = TranslationStackBuilder.Build(Request());
                var regularMatcher = regular.Matcher;
                File.WriteAllText(Path.Combine(folder, "TextMapJP.json"), """{"1":"海に行こう","3":"三番","4":"四番"}""");
                string medium = Path.Combine(folder, "TextMap_MediumJP.json");
                File.WriteAllText(medium, """{"2":{"value":"風が強くなってきた。"}}""");
                string mediumOnly = Path.Combine(folder, "TextMap_MediumEN.json");
                File.WriteAllText(mediumOnly, """{"2":"Only one entry"}""");
                Assert.Throws<LocalMapException>(() => LocalSubtitlePair.Import(_game, "EN", "JP", folder));
                File.Delete(mediumOnly);
                var pair = LocalSubtitlePair.Import(_game, "EN", "JP", folder);
                // The two BranchB values have identical OCR keys and different translations.
                Assert.AreEqual(2, pair.Count);
                pair.Select();
                Assert.AreEqual(pair, LocalSubtitlePair.Selected(_game, "EN"));
                Assert.IsNull(LocalSubtitlePair.Selected(_game, "JP"));
                Assert.IsNull(LocalSubtitlePair.Selected("StarRail", "EN"));
                Assert.IsFalse(LearnWords.Supports(Request(local: pair)));
                var local = TranslationStackBuilder.Build(Request(local: pair));
                var matcher = local.Matcher;
                var resolver = new SubtitleResolver();
                var result = resolver.Resolve(BranchA, "", null, matcher, local.Dictionary);
                Assert.AreEqual("風が強くなってきた。", SubtitleComposer.Compose(result, true, null, null, "Ada").Content);

                File.WriteAllText(medium, """{"2":"別の行"}""");
                var changed = LocalSubtitlePair.Import(_game, "EN", "JP", folder);
                changed.Select();
                var next = TranslationStackBuilder.Build(Request(local: changed));
                var nextMatcher = next.Matcher;
                Assert.AreEqual("別の行", resolver.Resolve(BranchA, "", null, nextMatcher, next.Dictionary).Content);
                File.WriteAllText(medium, "{\"2\":\"broken\"");
                Assert.Throws<LocalMapException>(() => LocalSubtitlePair.Import(_game, "EN", "JP", folder));
                Assert.AreEqual(changed, LocalSubtitlePair.Selected(_game, "EN"));
                LocalSubtitlePair.Disable(_game, "EN");
                Assert.IsNull(LocalSubtitlePair.Selected(_game, "EN"));
                var again = TranslationStackBuilder.Build(Request());
                var againMatcher = again.Matcher;
                Assert.AreEqual("Poprzednie napisy", resolver.Resolve(BranchA, "", null, againMatcher, again.Dictionary).Content);
            }
            finally
            {
                GameDataPaths.TestRoot = data;
                _game = game;
                Config.Remove("LocalSubtitles.Genshin.EN");
                Config.Remove("LocalSubtitles.Genshin.EN.JP");
            }
        }

        // Windows refuses to delete a file that is being read, so an update can leave the joined file of the old texts behind.
        [TestMethod]
        public void AJoinedDictionaryOlderThanItsSources_IsJoinedAgain_EvenWhileItIsHeldOpen()
        {
            string folder = Directory.CreateTempSubdirectory("kaption-joined-").FullName;
            try
            {
                string en = Path.Combine(folder, "TextMapEN.json"), de = Path.Combine(folder, "TextMapDE.json");
                string Join() => GI_Subtitles.Common.VoiceContentHelper.CreateVoiceContentDictionary(en, de, "", null)["The harbor is quiet."];
                File.WriteAllText(en, """{"1":"The harbor is quiet."}""");
                File.WriteAllText(de, """{"1":"Der Hafen ist still."}""");
                Assert.AreEqual("Der Hafen ist still.", Join());
                string joined = Directory.GetFiles(folder, "TextMapEN_TextMapDE*").Single();
                using (File.OpenRead(joined))
                {
                    File.WriteAllText(de, """{"1":"Im Hafen ist es ruhig."}""");
                    File.SetLastWriteTimeUtc(de, File.GetLastWriteTimeUtc(joined).AddSeconds(1));
                    Assert.AreEqual("Im Hafen ist es ruhig.", Join());
                }
                Assert.AreEqual("Im Hafen ist es ruhig.", Join());
            }
            finally { Directory.Delete(folder, true); }
        }

        private sealed class OnReport(Action<string> report) : IProgress<(int Percent, string Message)>
        {
            public void Report((int Percent, string Message) value) => report(value.Message);
        }

        // The next version of a game gives the same number to another line.
        [TestMethod]
        public void TextsReplacedBetweenTheTwoReads_AreNotMixed()
        {
            string folder = Directory.CreateTempSubdirectory("kaption-replaced-").FullName;
            try
            {
                string en = Path.Combine(folder, "TextMapEN.json"), de = Path.Combine(folder, "TextMapDE.json");
                File.WriteAllText(en, """{"1":"The harbor is quiet."}""");
                File.WriteAllText(de, """{"1":"Der Hafen ist still."}""");
                bool replaced = false;
                var progress = new OnReport(step =>
                {
                    if (replaced || step != "Loading output language...") return;
                    replaced = true;
                    File.WriteAllText(en, """{"1":"Follow me.","2":"The harbor is quiet."}""");
                    File.WriteAllText(de, """{"1":"Folge mir.","2":"Der Hafen ist still."}""");
                    File.SetLastWriteTimeUtc(en, DateTime.UtcNow.AddSeconds(2));
                });
                var joined = GI_Subtitles.Common.VoiceContentHelper.CreateVoiceContentDictionary(en, de, "", progress);
                Assert.IsTrue(replaced);
                Assert.AreEqual("Der Hafen ist still.", joined["The harbor is quiet."]);
                Assert.AreEqual("Folge mir.", joined["Follow me."]);
            }
            finally { Directory.Delete(folder, true); }
        }

        [TestMethod, DoNotParallelize]
        public void NonEnglishSource_DoesNotGuessNumbersNegationsOrAnEnglishPrediction()
        {
            string data = GameDataPaths.TestRoot;
            try
            {
                string folder = Directory.CreateDirectory(_graphDir).FullName;
                GameDataPaths.TestRoot = Path.Combine(folder, "data");
                const string spanish = "La biblioteca cierra hoy a las cinco.";
                const string japanese = "今日の図書館は午後五時までです。";
                File.WriteAllText(Path.Combine(folder, "TextMapES.json"),
                    $$"""{"1":"{{spanish}}","2":"Sí, voy contigo.","3":"Si voy contigo...","4":"El puente está abierto."}""");
                File.WriteAllText(Path.Combine(folder, "TextMapJP.json"),
                    $$"""{"1":"{{japanese}}","2":"はい、一緒に行きます。","3":"一緒に行くなら……","4":"橋が開いています。"}""");
                var resolver = new SubtitleResolver();
                var toJapanese = LocalSubtitlePair.Import("Genshin", "ES", "JP", folder);
                var first = TranslationStackBuilder.Build(Request(local: toJapanese));
                var es = first.Matcher;
                var english = LoadContext(new Dictionary<string, string> { [RootLine] = "English graph" });
                Assert.AreEqual(japanese, resolver.Resolve("¡La biblioteca\nCIERRA hoy a las cinco!", "", english, es, first.Dictionary).Content);
                Assert.IsTrue(string.IsNullOrEmpty(resolver.Resolve(RootLine, Npc, english, es, first.Dictionary).Content));
                foreach (string absent in new[] { "La biblioteca cierra hoy a las seis.", "El puente no está abierto.",
                             "La biblioteca cierra hoy", "Si voy contigo.", "Sí, voy contigo." })
                    Assert.IsTrue(string.IsNullOrEmpty(es.FindClosestMatch(absent, out _)), absent);
                // A negation on a row of its own is looked up with the row under it and never dropped.
                var probe = QuickTranslateSegmenter.ProbeWith(es);
                Assert.AreEqual("橋が開いています。", QuickTranslateSegmenter.Segment(["El", "puente está abierto."], probe).Single().Translation);
                var negated = QuickTranslateSegmenter.Segment(["No", "El puente está abierto."], probe);
                Assert.AreEqual("No", negated[0].Source);
                Assert.IsFalse(negated[0].IsMatched);
                var reverse = LocalSubtitlePair.Import("Genshin", "JP", "ES", folder);
                var second = TranslationStackBuilder.Build(Request(local: reverse));
                var jp = second.Matcher;
                var selection = QuickTranslateSegmenter.Segment([japanese], QuickTranslateSegmenter.ProbeWith(jp));
                Assert.AreEqual(spanish, selection[0].Translation);
                Assert.AreEqual(spanish, resolver.Resolve("今日の図書館は\n午後五時までです！", "", null, jp, second.Dictionary).Content);
                Assert.IsTrue(string.IsNullOrEmpty(jp.FindClosestMatch("今日の図書館は午前五時までです。", out _)));
                Assert.IsTrue(string.IsNullOrEmpty(jp.FindClosestMatch("今日の図書館は午後六時までです。", out _)));
                const string chinese = "图书馆今天五点关门。";
                File.WriteAllText(Path.Combine(folder, "TextMapCHS.json"), $$"""{"1":"{{chinese}}"}""");
                var fromChinese = LocalSubtitlePair.Import("Genshin", "CHS", "ES", folder);
                var zh = new OptimizedMatcher(fromChinese, fromChinese.Read(null));
                Assert.AreEqual(spanish, QuickTranslateSegmenter.Segment([chinese], QuickTranslateSegmenter.ProbeWith(zh))[0].Translation);
                Assert.Throws<LocalMapException>(() => LocalSubtitlePair.Import("Genshin", "JP", "PL", folder));
                Assert.Throws<LocalMapException>(() => LocalSubtitlePair.Import("Genshin", "JP", "JP", folder));
                Assert.Throws<LocalMapException>(() => LocalSubtitlePair.Import("ZZZ", "JP", "ES", folder));

                // A missing umlaut can turn a suggestion into a past event. Suppress both readings when ambiguous.
                const string german = "Die Straße führt direkt zum Schloss.";
                const string indonesian = "Jalan ini langsung menuju istana.";
                File.WriteAllText(Path.Combine(folder, "TextMapDE.json"),
                    $$"""{"1":"{{german}}","2":"Er konnte dir helfen.","3":"Er könnte dir helfen.","4":"Wir müssen die Maße prüfen.","5":"Wir müssen die Masse prüfen.","6":"Wie geht es dir, {NICKNAME}?"}""");
                File.WriteAllText(Path.Combine(folder, "TextMapID.json"),
                    $$"""{"1":"{{indonesian}}","2":"Dia bisa membantumu waktu itu.","3":"Mungkin dia bisa membantumu.","4":"Periksa ukuran.","5":"Periksa massa.","6":"Apa kabarmu?"}""");
                var toIndonesian = LocalSubtitlePair.Import("StarRail", "DE", "ID", folder);
                var de = new OptimizedMatcher(toIndonesian, toIndonesian.Read(null));
                Assert.AreEqual(indonesian, de.FindClosestMatch(german, out _));
                foreach (string absent in new[] { "Die StraBe führt direkt zum Schloss.", "Er konnte dir helfen.", "Er könnte dir helfen.",
                    "Wir müssen die Maße prüfen.", "Wir müssen die Masse prüfen." })
                    Assert.IsTrue(string.IsNullOrEmpty(de.FindClosestMatch(absent, out _)), absent);
                var renamed = new OptimizedMatcher(toIndonesian, toIndonesian.Read(null, "Rina"));
                Assert.AreEqual("Apa kabarmu?", renamed.FindClosestMatch("Wie geht es dir, Rina?", out _));
                Assert.IsTrue(string.IsNullOrEmpty(renamed.FindClosestMatch("Wie geht es dir, Mira?", out _)));
                Assert.IsFalse(File.ReadAllText(toIndonesian.FilePath()).Contains("Rina"));
                foreach (string spelling in new[] { "Die Straße hier", "Die Strasse hier" })
                {
                    var variants = new Dictionary<string, string>
                    {
                        ["1"] = "Die Straße hier", ["2"] = "Die Strasse hier", ["3"] = spelling, ["4"] = german
                    };
                    File.WriteAllText(Path.Combine(folder, "TextMapDE.json"), System.Text.Json.JsonSerializer.Serialize(variants));
                    File.WriteAllText(Path.Combine(folder, "TextMapID.json"),
                        $$"""{"1":"Sama","2":"Sama","3":"Lain","4":"{{indonesian}}"}""");
                    var safe = LocalSubtitlePair.Import("StarRail", "DE", "ID", folder).Read(null);
                    Assert.AreEqual(1, safe.Count);
                    Assert.IsTrue(safe.ContainsValue(indonesian));
                }

                File.WriteAllText(Path.Combine(folder, "TextMapES.json"),
                    """{"1":"Hola, {NICKNAME}","2":"Hola, Jose","3":"Buenos días, {NICKNAME}","4":"Buenos días, José","5":"Buenos días, José","6":"Nos vemos mañana."}""");
                File.WriteAllText(Path.Combine(folder, "TextMapID.json"),
                    $$"""{"1":"A","2":"B","3":"C","4":"D","5":"E","6":"{{indonesian}}"}""");
                var names = LocalSubtitlePair.Import("StarRail", "ES", "ID", folder).Read(null, "José");
                Assert.AreEqual(1, names.Count);
                Assert.IsTrue(names.ContainsValue(indonesian));
                // No live dictionary is required to reject the deferred name collision.
                File.WriteAllText(Path.Combine(folder, "TextMapES.json"),
                    """{"1":"Hola, {NICKNAME}","2":"Hola, Jose"}""");
                var deferred = LocalSubtitlePair.Import("StarRail", "ES", "ID", folder);
                deferred.VerifyForRestart("Mira");
                Assert.AreEqual(MapFailure.NoMatches,
                    Assert.Throws<LocalMapException>(() => deferred.VerifyForRestart("José")).Reason);

                File.WriteAllText(Path.Combine(folder, "TextMapDE.json"), $$"""{"6":"{{german}}"}""");
                var toGerman = LocalSubtitlePair.Import("StarRail", "ID", "DE", folder);
                var id = new OptimizedMatcher(toGerman, toGerman.Read(null));
                Assert.AreEqual(german, id.FindClosestMatch(indonesian, out _));
                Assert.IsTrue(string.IsNullOrEmpty(id.FindClosestMatch("Jalan ini tidak langsung menuju istana.", out _)));
            }
            finally { GameDataPaths.TestRoot = data; }
        }

        [TestMethod]
        public void LocalReader_DropsAnUncertainRowAndRestartsOnlyForIncompatibleRecognizers()
        {
            Assert.IsFalse(LocalSourceText.CanRead([]));
            Assert.IsFalse(LocalSourceText.CanRead([new TextBlockInfo { Confidence = .98f }, new TextBlockInfo { Confidence = .61f }]));
            Assert.IsTrue(LocalSourceText.CanRead([new TextBlockInfo { Confidence = .98f }]));
            string Name(string id, string source) => OcrModelProfiles.Resolve(id, source).ModelName;
            var unified = Name(OcrModelProfiles.RecommendedId, "EN");
            var latin = Name(OcrModelProfiles.CompatibilityId, "EN");
            var japanese = Name(OcrModelProfiles.CompatibilityId, "JP");
            Assert.AreNotEqual(LocalSourceText.Key("あと15秒待ってください", "JP"), LocalSourceText.Key("あと1.5秒待ってください", "JP"));
            Assert.AreNotEqual(LocalSourceText.Key("请等我15分钟再走。", "CHS"), LocalSourceText.Key("请等我1.5分钟再走。", "CHS"));
            Assert.AreEqual(LocalSourceText.Key("IŞIKLARI AÇIN", "TR"), LocalSourceText.Key("ışıkları açın", "TR"));
            Assert.AreNotEqual(LocalSourceText.Key("Işıkları açın", "TR"), LocalSourceText.Key("İşıkları açın", "TR"));
            foreach (var code in new[] { "CHS", "CHT", "FR", "IT", "PT", "TR" })
            {
                Assert.IsTrue(LocalTextMaps.Sources("Genshin").Contains(code));
                Assert.AreEqual(code is not ("TR" or "IT"), LocalTextMaps.Sources("StarRail").Contains(code));
                Assert.IsFalse(GI_Subtitles.Views.SettingsWindow.ReaderMustRestart(unified, code));
                Assert.IsTrue(GI_Subtitles.Views.SettingsWindow.ReaderMustRestart(latin, code));
                Assert.IsTrue(GI_Subtitles.Views.SettingsWindow.ReaderMustRestart(japanese, code));
            }
            Assert.IsFalse(GI_Subtitles.Views.SettingsWindow.ReaderMustRestart(unified, "JP"));
            Assert.IsFalse(GI_Subtitles.Views.SettingsWindow.ReaderMustRestart(latin, "ES"));
            Assert.IsTrue(GI_Subtitles.Views.SettingsWindow.ReaderMustRestart(latin, "JP"));
            Assert.IsTrue(GI_Subtitles.Views.SettingsWindow.ReaderMustRestart(japanese, "EN"));
        }

        [TestMethod, DoNotParallelize]
        public void LocalPair_StandaloneSplitFilesKeepUnsignedStarRailIdsAndRejectIncompleteOrDamagedMaps()
        {
            string data = GameDataPaths.TestRoot;
            try
            {
                string folder = Directory.CreateDirectory(_graphDir).FullName;
                GameDataPaths.TestRoot = Path.Combine(folder, "data");
                var input = Path.Combine(folder, "TextMapEN.json");
                var target = Path.Combine(folder, "TextMapES");
                File.WriteAllText(input, $$"""{"18446744073709551614":"{{RootLine}}","18446744073709551615":"{{BranchA}}"}""");
                File.WriteAllText(target + "_0.json", """{"18446744073709551615":"Los barcos salen pronto."}""");
                LocalSubtitlePair Import() => LocalSubtitlePair.Import("StarRail", "EN", "ES", folder);
                Assert.AreEqual(MapFailure.Incomplete, Assert.Throws<LocalMapException>(() => Import()).Reason);
                File.WriteAllText(target + "_1.json", """{"18446744073709551614":"Vamos al puerto."}""");
                var pair = Import();
                File.Delete(input);
                var request = Request(local: pair);
                Assert.IsTrue(TranslationStackBuilder.FilesPresent(request));
                var first = TranslationStackBuilder.Build(request);
                var firstMatcher = first.Matcher;
                var warm = TranslationStackBuilder.Build(request);
                var warmMatcher = warm.Matcher;
                Assert.AreEqual("Vamos al puerto.", new SubtitleResolver().Resolve(RootLine, "", null, warmMatcher, warm.Dictionary).Content);
                File.WriteAllText(pair.FilePath(), """{"hello":"wrong index"}""");
                Assert.Throws<LocalMapException>(() => TranslationStackBuilder.Build(request));
                File.WriteAllText(input, """{"1":"unrelated"}""");
                Assert.AreEqual(MapFailure.NoMatches, Assert.Throws<LocalMapException>(() => Import()).Reason);
                File.WriteAllText(input, "{\"1\":\"" + new string('a', 150000) + "\"}");
                Assert.Throws<LocalMapException>(() => Import());
            }
            finally { GameDataPaths.TestRoot = data; }
        }

        [TestMethod]
        public void Reload_KeepsTranslatingWhileTheNewPackBuilds_ThenPaintsTheNewLineNotTheCachedOne()
        {
            InstallPack("stary A", "stary B");
            var running = TranslationStackBuilder.Build(Request());
            IGameDialogueContext context = LoadContext(running.Dictionary);
            var dictionary = running.Dictionary;
            var matcher = running.Matcher;
            var resolver = new SubtitleResolver();

            // Mid-conversation predictions still contain the old pack's Polish translations.
            Assert.AreEqual("Chodźmy do portu", resolver.Resolve(RootLine, Npc, context, matcher, dictionary).Content);

            InstallPack("nowy A", "nowy B");
            using var release = new ManualResetEventSlim();
            Task<BuiltStack> build = Task.Run(() =>
            {
                release.Wait(TimeSpan.FromSeconds(60));
                return TranslationStackBuilder.Build(Request());
            });
            try
            {
                Assert.IsFalse(build.IsCompleted);
                for (int tick = 0; tick < 5; tick++)
                    Assert.AreEqual("Chodźmy do portu", resolver.Resolve(RootLine, Npc, context, matcher, dictionary).Content);
                release.Set();
                var deadline = DateTime.UtcNow.AddSeconds(60);
                while (!build.IsCompleted && DateTime.UtcNow < deadline)
                    Assert.AreEqual("Chodźmy do portu", resolver.Resolve(RootLine, Npc, context, matcher, dictionary).Content);
                Assert.IsTrue(build.IsCompleted, "the build did not finish");
            }
            finally
            {
                release.Set();   // never leave the worker waiting if an assertion above threw
            }

            var next = build.GetAwaiter().GetResult();
            var retired = TranslationStackSwap.Swap(ref dictionary, ref matcher, ref context, next, newContext: null, resetStayingContext: true);

            Assert.AreSame(running.Matcher, retired);
            Assert.AreSame(next.Dictionary, dictionary);
            var after = resolver.Resolve(BranchA, Npc, context, matcher, dictionary);
            Assert.AreEqual("nowy A", after.Content, "the new pack's line, not the old one the context had cached");
            Assert.AreEqual(ResolutionSource.Matcher, after.Source);

        }
    }
}
