using System;
using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Services.QuickTranslate;
using GI_Subtitles.Services.Translation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class QuickTranslateSegmenterTests
    {
        private const string Title = "Kamisato Art: Hyouka";
        private const string Desc =
            "Summons blooming ice to launch nearby opponents, dealing AoE Cryo DMG. " +
            "The ice lingers for a while, then shatters into frost that slows opponents down considerably.";
        private const string Desc2 =
            "Unleashes a cutting storm of frost that follows the character, continuously dealing Cryo DMG " +
            "to all opponents caught within its range for the whole duration.";
        private const string NaKey = "Normal Attack";
        private const string NaDesc =
            "Normal Attack\nPerform up to 5 rapid strikes using a polearm that hits harder with every swing.\n" +
            "Charged Attack\nConsumes a certain amount of Stamina to lunge forward.";
        private const string HsrKey = "Deals Ice DMG equal to 1[i]% of March 7th's ATK to a single target enemy.";

        private static readonly Dictionary<string, string> Dict = new Dictionary<string, string>
        {
            [Title] = "Sztuka Kamisato: Hyouka",
            [Desc] = "OPIS-HYOUKA",
            [Desc2] = "OPIS-BURZA",
            [NaKey] = "Atak podstawowy",
            [NaDesc] = "OPIS-ATAK",
            [HsrKey] = "Zadaje obrażenia Lodowe równe 1[i]% ATK March 7th jednemu wrogowi.",
            ["Elemental Skill"] = "Umiejętność żywiołu",
            ["Summons"] = "Przyzywa",
            ["Cryo"] = "Kriogeniczny",
        };

        private static OptimizedMatcher _matcher;

        [ClassInitialize]
        public static void Init(TestContext _) => _matcher = new OptimizedMatcher(Dict, "EN");

        private static MatchProbe Match(string text) => QuickTranslateSegmenter.ProbeWith(_matcher).Match(text);

        private static IReadOnlyList<QuickTranslateSegment> Run(params string[] lines) =>
            QuickTranslateSegmenter.Segment(lines, Match);

        [TestMethod]
        public void ItemLookups_KeepTheRightGameAcrossStorefronts()
        {
            Assert.IsNull(ItemGlossary.ForWindow("browser", "Path of Exile 2"));
            Assert.IsNull(ItemGlossary.ForWindow("PathOfExileSteam", "Launcher"));
            var first = ItemGlossary.ForWindow("PathOfExile_x64.exe", "Path of Exile");
            var second = ItemGlossary.ForWindow("PathOfExileSteam", "Path of Exile 2");
            Assert.IsNotNull(first);
            Assert.IsNotNull(second);
            Assert.AreNotEqual(first.GameId, second.GameId);
            Assert.IsNull(GI_Subtitles.Services.Games.GameRegistry.Current.ProfileOf(second.GameId),
                "A manual item reader must never start the dialogue timer or request a pack.");
            Assert.AreEqual(first.GameId, ItemGlossary.ForWindow("PathOfExile_x64EGS.exe", "Path of Exile")?.GameId);
            Assert.AreEqual(second.GameId, ItemGlossary.ForWindow("PathOfExileEGS", "Path of Exile 2")?.GameId);
        }

        [TestMethod]
        public void WrappedModifiers_NeverTurnARestrictionOrPenaltyIntoAnUnconditionalBonus()
        {
            var glossary = ItemGlossary.ForWindow("PathOfExileSteam", "Path of Exile 2");
            var segments = glossary.Translate([
                "+ 24 % to Cold Resistance",
                "Adds 2 to 19 Lightning", "Damage to Attacks",
                "Adds 3 to 27 Cold Damage", "to Attacks",
                "40% increased Physical Damage", "taken",
                "-", "12% increased Attack Speed",
                "—", "18% increased Attack Speed",
                "15% increased Energy Shield", "Recharge Rate",
                "30% increased Armour", "Break Duration",
                "9% increased Critical Hit Chance", "for Spells",
                "12% increased Armour", "gained from Shields",
                "10% increased Spirit", "Reservation Efficiency of Skills",
                "24% increased Armour and Energy Shield", "Recovery Rate",
                "20% increased Movement Speed", "per Frenzy Charge",
                "-18% to Fire Resistance",
                "25% increased Cast Speed while stationary",
                "+1 5 to Dexterity",
                "+73 to maximum Life",
            ]);
            var matches = segments.Where(s => s.IsMatched).Select(s => s.Translation).ToArray();
            Assert.AreEqual(7, matches.Length, Dump(segments));
            StringAssert.Contains(matches[0], "+24%");
            CollectionAssert.AreEqual(new[] { "2", "19" },
                System.Text.RegularExpressions.Regex.Matches(matches[1], "[0-9]+").Select(n => n.Value).ToArray());
            StringAssert.Contains(matches[1], "atak");
            StringAssert.Contains(matches[2], "atak");
            StringAssert.Contains(matches[3], "ładowania");
            StringAssert.Contains(matches[4], "rozbicia");
            StringAssert.Contains(matches[5], "zaklęciem");
            StringAssert.Contains(matches[6], "+73");
            string unknown = string.Join(" ", segments.Where(s => !s.IsMatched).Select(s => s.Source)).Replace('\n', ' ');
            StringAssert.Contains(unknown, "per Frenzy Charge");
            StringAssert.Contains(unknown, "40% increased Physical Damage taken");
            StringAssert.Contains(unknown, "- 12% increased Attack Speed");
            StringAssert.Contains(unknown, "— 18% increased Attack Speed");
            StringAssert.Contains(unknown, "12% increased Armour gained from Shields");
            StringAssert.Contains(unknown, "10% increased Spirit Reservation Efficiency of Skills");
            StringAssert.Contains(unknown, "24% increased Armour and Energy Shield Recovery Rate");
            StringAssert.Contains(unknown, "-18% to Fire Resistance");
        }

        // "50% less Life" beside a misread row would pass for the whole rule and hide its condition. So a phrase may not stand
        // in another text at all, and a sentence not as the second half of a longer one.
        [TestMethod]
        public void ShippedDescriptions_HoldNoTextThatIsAPieceOfAnotherRule()
        {
            using var file = typeof(ItemGlossary).Assembly.GetManifestResourceStream("Kaption.QuickTranslate.TextMap.PoE2.json");
            if (file == null) Assert.Inconclusive("The public copy leaves the game's texts out.");
            var texts = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(file).Keys
                .Select(text => (Text: text, Letters: string.Concat(text.Where(char.IsLetterOrDigit)).ToLowerInvariant())).ToList();
            bool IsPiece((string Text, string Letters) piece) => piece.Text.EndsWith('.')
                ? texts.Any(whole => whole.Text.Length > piece.Text.Length && whole.Text.Contains(char.ToLowerInvariant(piece.Text[0]) + piece.Text[1..], StringComparison.Ordinal))
                : texts.Any(whole => whole.Letters.Length > piece.Letters.Length && whole.Letters.Contains(piece.Letters, StringComparison.Ordinal));
            // A heading such as "Monsters gain:" promises nothing by itself.
            var pieces = texts.AsParallel().AsOrdered().Where(text => !text.Text.EndsWith(':') && IsPiece(text)).Select(text => text.Text);
            Assert.AreEqual("", string.Join(" | ", pieces));
        }

        [TestMethod]
        public void SkillDescription_ForgivesMisreadLettersButNeverAChangedRule()
        {
            var glossary = ItemGlossary.ForWindow("PathOfExileSteam", "Path of Exile 2");
            using var file = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes("""
                {
                  "While active, your Traps deal more Fire damage but cannot be thrown again until 3 seconds have passed.": "PUŁAPKI",
                  "Helps Spells that are not aimed at the ground while you are above 90% Mana.": "ZAKLĘCIA",
                  "Helps Attacks if you have ever Blocked in the last 1, 2 or 3 seconds.": "ATAKI",
                  "Helps Trap Skills. Traps from helped Skills do not move after landing.": "PIERWSZY",
                  "Helps Trap Skills. Traps from helped Skills do not move after landing. They also increase your Armour.": "DRUGI"
                }
                """));
            var descriptions = ItemDescriptions.Load(file);
            string Translated(params string[] rows) => string.Join("+",
                glossary.Translate(["Requires: Level 14, 30 Int", .. rows, "Some other row"], descriptions).Where(s => s.IsMatched).Select(s => s.Translation));

            // "While" also opens the condition of a wrapped modifier. The reader lost a space and mistook two letters.
            Assert.AreEqual("PUŁAPKI", Translated("While active, yourTraps deal more Fire damaqe but", "cannot be thrown again untiI 3 seconds have passed."));
            string[] first = ["Helps Trap Skills. Traps from helped Skills do not", "move after landing."];
            Assert.AreEqual("PIERWSZY", Translated(first));
            Assert.AreEqual("DRUGI", Translated([.. first, "They also increase your Armour."]));

            foreach (var (rule, changed) in new[] { ("cannot", "can"), ("3 seconds", "8 seconds"), ("Fire", "Cold"), ("more", "less") })
                Assert.AreEqual("", Translated("While active, your Traps deal more Fire damage but".Replace(rule, changed),
                    "cannot be thrown again until 3 seconds have passed.".Replace(rule, changed)), changed);
            Assert.AreEqual("", Translated("Helps Trap Skills. Traps from helped Skills do", "move after landing."));
            Assert.AreEqual("PIERWSZY", Translated([.. first, "They also decrease your Armour."]));

            const string aimed = "Helps Spells that are not aimed at the ground while you are above 90% Mana.";
            const string thrown = "While active, your Traps deal more Fire damage but cannot be thrown again until 3 seconds have passed.";
            const string blocked = "Helps Attacks if you have ever Blocked in the last 1, 2 or 3 seconds.";
            Assert.AreEqual("ATAKI", Translated(blocked));
            Assert.AreEqual("ZAKLĘCIA", Translated(aimed.Replace("90%", "90 %")));
            foreach (string changed in new[] { aimed.Replace("not", "now"), aimed.Replace("90%", "9.0%"), aimed.Replace("90%", "9 . 0%"),
                aimed.Replace("90%", "-90%"), aimed.Replace("90%", "— 90 %"), aimed.Replace("90%", "90"),
                thrown.Replace("cannot", "can now"), thrown.Replace("3 seconds", "34 econds"),
                blocked.Replace("ever", "never"), blocked.Replace("1, 2", "1.2") })
                Assert.AreEqual("", Translated(changed), changed);
        }

        [TestMethod]
        public void TitlePlusDescription_YieldsTwoSegments()
        {
            var segs = Run(Title,
                "Summons blooming ice to launch nearby opponents, dealing",
                "AoE Cryo DMG. The ice lingers for a while, then shatters",
                "into frost that slows opponents down considerably.");

            Assert.AreEqual(2, segs.Count, Dump(segs));
            Assert.AreEqual("Sztuka Kamisato: Hyouka", segs[0].Translation);
            Assert.AreEqual("OPIS-HYOUKA", segs[1].Translation);
            Assert.IsTrue(segs.All(s => s.IsMatched));
        }

        [TestMethod]
        public void DescriptionWrappedAcrossLines_OneSegment()
        {
            var segs = Run(
                "Summons blooming ice to launch nearby opponents, dealing",
                "AoE Cryo DMG. The ice lingers for a while, then shatters",
                "into frost that slows opponents down considerably.");

            Assert.AreEqual(1, segs.Count, Dump(segs));
            Assert.AreEqual(Desc, segs[0].EnglishKey);
        }

        [TestMethod]
        public void NextKeyNotSwallowed()
        {
            var segs = Run(
                "Summons blooming ice to launch nearby opponents, dealing",
                "AoE Cryo DMG. The ice lingers for a while, then shatters",
                "into frost that slows opponents down considerably.",
                "Unleashes a cutting storm of frost that follows the character,",
                "continuously dealing Cryo DMG to all opponents caught within",
                "its range for the whole duration.");

            Assert.AreEqual(2, segs.Count, Dump(segs));
            Assert.AreEqual("OPIS-HYOUKA", segs[0].Translation);
            Assert.AreEqual("OPIS-BURZA", segs[1].Translation);
        }

        [TestMethod]
        public void TitleThenLongerKeyStartingWithIt_PrefersLongerKey()
        {
            var segs = Run("Normal Attack",
                "Perform up to 5 rapid strikes using a polearm that hits harder with every swing.",
                "Charged Attack",
                "Consumes a certain amount of Stamina to lunge forward.");

            Assert.AreEqual(1, segs.Count, Dump(segs));
            Assert.AreEqual("OPIS-ATAK", segs[0].Translation);
        }

        // Genshin Normal Attack is itself a key. Many skills also share the first sentence.
        private const string NaA = "Normal Attack\nPerforms up to 5 rapid strikes.\nCharged Attack\nConsumes Stamina to fire a piercing arrow.\nPlunging Attack\nPlunges from mid-air to strike the ground.";
        private const string NaB = "Normal Attack\nPerforms up to 5 rapid strikes.\nCharged Attack\nConsumes Stamina to unleash a flurry of icy slashes.\nPlunging Attack\nPlunges from mid-air to strike the ground.";
        private const string NaC = "Normal Attack\nPerforms up to 5 rapid strikes.\nCharged Attack\nConsumes Stamina to dash forward and cut through enemies.\nPlunging Attack\nPlunges from mid-air to strike the ground.";

        [TestMethod]
        public void SharedHeaderAndFirstSentence_ResolvesToTheRightDescription()
        {
            var dict = new Dictionary<string, string>
            {
                ["Normal Attack"] = "Atak podstawowy",
                [NaA] = "OPIS-A",
                [NaB] = "OPIS-B",
                [NaC] = "OPIS-C",
            };
            var m = new OptimizedMatcher(dict, "EN");
            var segs = QuickTranslateSegmenter.Segment(NaB.Split('\n'),
                QuickTranslateSegmenter.ProbeWith(m));

            Assert.AreEqual(1, segs.Count, Dump(segs));
            Assert.AreEqual("OPIS-B", segs[0].Translation);
        }

        [TestMethod]
        public void AmbiguousFuzzyPrefix_IsNotGuessed()
        {
            // A single OCR error within the shared prefix gives no evidence for choosing either skill.
            var dict = new Dictionary<string, string>
            {
                ["Increases the DMG dealt by allies by a large amount for several turns. Afterwards, heals all allies."] = "LECZY",
                ["Increases the DMG dealt by allies by a large amount for several turns. Afterwards, shields all allies."] = "OSLANIA",
            };
            var m = new OptimizedMatcher(dict, "EN");
            var segs = QuickTranslateSegmenter.Segment(
                new[] { "Increases the DMG dea1t by allies by a large amount for several turns." },
                QuickTranslateSegmenter.ProbeWith(m));

            Assert.AreEqual(1, segs.Count, Dump(segs));
            Assert.IsFalse(segs[0].IsMatched, Dump(segs));
        }

        [TestMethod]
        public void MarkupStrippedFromTranslation()
        {
            var dict = new Dictionary<string, string> { ["Has a 50% base chance to Freeze the target."] = "Ma 50% <u>bazowej szansy</u> na <i>zamrożenie</i> celu." };
            var m = new OptimizedMatcher(dict, "EN");
            var segs = QuickTranslateSegmenter.Segment(new[] { "Has a 50% base chance to Freeze the target." },
                QuickTranslateSegmenter.ProbeWith(m));

            Assert.AreEqual("Ma 50% bazowej szansy na zamrożenie celu.", segs[0].Translation);
        }

        [TestMethod]
        public void JunkLinesBecomeUnmatched()
        {
            var segs = Run("Lv. 10", Title, "CD: 10s");

            Assert.AreEqual(3, segs.Count, Dump(segs));
            Assert.IsFalse(segs[0].IsMatched);
            Assert.AreEqual("Sztuka Kamisato: Hyouka", segs[1].Translation);
            Assert.IsFalse(segs[2].IsMatched);
            Assert.AreEqual("CD: 10s", segs[2].Source);
        }

        [TestMethod]
        public void ConsecutiveUnmatchedLinesMerge()
        {
            var segs = Run("Lv. 10", "Upgrade", Title);

            Assert.AreEqual(2, segs.Count, Dump(segs));
            Assert.AreEqual("Lv. 10\nUpgrade", segs[0].Source);
        }

        [TestMethod]
        public void NothingMatches_AllUnmatched()
        {
            var segs = Run("zzqx vbnm", "lorem ipsum dolor sit amet consectetur");

            Assert.AreEqual(1, segs.Count);
            Assert.IsFalse(segs[0].IsMatched);
        }

        [TestMethod]
        public void SymbolOnlyLinesDropped()
        {
            var segs = Run("•", Title, "—");

            Assert.AreEqual(1, segs.Count, Dump(segs));
            Assert.IsTrue(segs[0].IsMatched);
        }

        [TestMethod]
        public void HsrPlaceholder_FilledFromSource()
        {
            var segs = Run("Deals Ice DMG equal to 50% of March 7th's ATK to a single target enemy.");

            Assert.AreEqual(1, segs.Count, Dump(segs));
            Assert.AreEqual("Zadaje obrażenia Lodowe równe 50% ATK March 7th jednemu wrogowi.", segs[0].Translation);
        }

        [TestMethod]
        public void EscapedNewlinesBecomeRealNewlines()
        {
            var dict = new Dictionary<string, string> { ["Kamisato Art: Soumetsu"] = "Linia jeden\\nLinia dwa" };
            var m = new OptimizedMatcher(dict, "EN");
            var segs = QuickTranslateSegmenter.Segment(new[] { "Kamisato Art: Soumetsu" },
                QuickTranslateSegmenter.ProbeWith(m));

            Assert.AreEqual("Linia jeden\nLinia dwa", segs[0].Translation);
        }

        [TestMethod]
        public void OrderLines_SortsRowsThenColumns()
        {
            var lines = QuickTranslateSegmenter.OrderLines(new[]
            {
                ("second row", 52f, 10f, 20f),
                ("right", 11f, 300f, 20f),
                ("left", 10f, 10f, 20f),
            });

            CollectionAssert.AreEqual(new[] { "left right", "second row" }, lines.ToArray());
        }

        [TestMethod]
        public void OrderLines_SkipsEmptyText()
        {
            var lines = QuickTranslateSegmenter.OrderLines(new[] { ("", 1f, 1f, 10f), ("ok", 30f, 1f, 10f) });
            CollectionAssert.AreEqual(new[] { "ok" }, lines.ToArray());
        }

        [TestMethod]
        public void CapsRespected()
        {
            var many = Enumerable.Range(0, 300).Select(i => "unmatched line number " + i).ToArray();
            var segs = Run(many);

            int consumed = segs.Sum(s => s.Source.Split('\n').Length);
            Assert.IsTrue(consumed <= QuickTranslateSegmenter.MaxLines, $"consumed {consumed}");
        }

        [TestMethod]
        public void MatcherThrows_LineBecomesUnmatched()
        {
            var segs = QuickTranslateSegmenter.Segment(new[] { "anything" },
                new Func<string, MatchProbe>(_ => throw new InvalidOperationException("boom")));

            Assert.AreEqual(1, segs.Count);
            Assert.IsFalse(segs[0].IsMatched);
        }

        [TestMethod]
        public void EmptyInput_EmptyResult()
        {
            Assert.AreEqual(0, QuickTranslateSegmenter.Segment(Array.Empty<string>(), Match).Count);
            Assert.AreEqual(0, QuickTranslateSegmenter.Segment(null, Match).Count);
        }

        private static string Dump(IReadOnlyList<QuickTranslateSegment> segs) =>
            string.Join(" | ", segs.Select(s => $"[{(s.IsMatched ? "M" : "U")}] {s.Source.Replace("\n", "⏎")} => {s.Translation}"));
    }
}
