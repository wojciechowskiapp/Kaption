using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using GI_Subtitles.Services.Answers;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;
using PaddleOCRSharp;

namespace GI_Test
{
    /// <summary>A wrong answer in Polish makes the player choose something they did not mean, so the doubtful ones have to stay English.</summary>
    [TestClass]
    public class AnswersOnScreenTests
    {
        private static readonly Dictionary<string, string> Pack = new()
        {
            ["I'll go with you."] = "Pójdę z tobą.",
            ["I think he is telling the truth."] = "Myślę, że on mówi prawdę.",
            ["About the collab dolls with Ellie…"] = "W sprawie lalek z Ellie…",
            ["Eye of Graeae...?"] = "Oko Graeae...?",
            ["Knights of Favonius?"] = "Rycerze Favoniusa?",
            ["Go with him."] = "Idź z nim.",
            ["Take the silver ring."] = "Weź srebrny pierścień.",
            ["Take the silver pin."] = "Weź srebrną szpilkę.",
            ["Settings"] = "Ustawienia",
            ["No."] = "Nie.",
        };

        private static AnswerMatcher Matcher() => new(null, null, Pack, new OptimizedMatcher(Pack, "EN"));

        [TestMethod]
        public void DoubtfulText_StaysEnglish()
        {
            Assert.AreEqual("Pójdę z tobą.", Matcher().Match("I'll go with you.", []).Translation);
            Assert.IsNull(Matcher().Match("I think she is telling the truth.", []).Translation, "the other person");
            Assert.IsNull(Matcher().Match("Eye of Graeae", []).Translation, "the speaker's name");
            Assert.IsNull(Matcher().Match("Knights of Favonius", []).Translation, "a long name");
            Assert.IsNull(Matcher().Match("About the ollab dolls with lle.", []).Translation, "misread and alone");
            Assert.AreEqual("W sprawie lalek z Ellie…", Matcher().MatchBeside("About the ollab dolls with lle.").Translation, "misread beside a sure answer");
        }

        // The game's own dialogue data misses about a third of its short lines, so an answer it doesn't know may still have Polish.
        [TestMethod]
        public void AnswerTheGraphDoesNotKnow_IsTranslated_ButNotAButton()
        {
            var matcher = new AnswerMatcher(null, ["TALK_ROLE_PLAYER"], Pack, new OptimizedMatcher(Pack, "EN"));
            Assert.AreEqual("Pójdę z tobą.", matcher.Match("I'll go with you.", []).Translation);
            Assert.IsNull(matcher.Match("Settings", []).Translation, "a button of the page around a film");
            Assert.IsNull(matcher.Match("Knights of Favonius", []).Translation, "a name");
        }

        public class TwoWays : System.Reflection.DispatchProxy
        {
            protected override object Invoke(System.Reflection.MethodInfo method, object[] args) => method.Name != nameof(IGameDialogueContext.GetOptionLinesByText) ? null :
                (IReadOnlyList<AnswerCandidate>)[new(1, "Go with him.", OptimizedMatcher.NormalizeInput("Go with him.", true), "Idź z nim."), new(2, "Go with him.", OptimizedMatcher.NormalizeInput("Go with him.", true), "Idźcie z nim.")];
        }

        [TestMethod]
        public void AnswerTheGameTranslatesInTwoWays_StaysEnglish()
        {
            var context = System.Reflection.DispatchProxy.Create<IGameDialogueContext, TwoWays>();
            Assert.IsNull(new AnswerMatcher(context, ["TALK_ROLE_PLAYER"], Pack, new OptimizedMatcher(Pack, "EN")).Match("Go with him.", []).Translation);
        }

        // A film fills the screen and the player marked the dialogue by hand: a tall area, a low one, the usual one, all of it.
        [TestMethod]
        [DataRow(304, 708, 2056, 730)]
        [DataRow(299, 854, 2053, 550)]
        [DataRow(417, 974, 1794, 461)]
        [DataRow(256, 950, 2048, 418)]
        [DataRow(0, 0, 2560, 1440)]
        public void Film_IsFoundWhateverAreaIsMarked(int x, int y, int width, int height)
        {
            var film = AnswerGeometry.FilmPicture(new(x, y, width, height), GameRegionProfile.Get("Genshin"), new(0, 0, 2560, 1440));
            var right = new Rectangle(film.X + film.Width / 2, film.Y + film.Height / 5, film.Width / 2, film.Height * 62 / 100);
            Assert.IsTrue(right.Contains(new Rectangle(1700, 930, 620, 165)), $"both answers of the menu, film {film}");
        }

        [TestMethod]
        public void TwoAlikeRows_StayEnglish_BesideASureAnswer()
        {
            var rows = AnswerRows.Build([new("I'll go with you.", new(60, 0, 200, 30)), new("I'll go with you", new(60, 80, 200, 30)), new("About the collab dolls with Ellie…", new(60, 160, 300, 30))],
                [], new Rectangle(0, 0, 600, 300), 30, 0, []);
            var matches = Matcher().MatchAll(rows, [], 30);
            Assert.IsNull(matches[0].Translation);
            Assert.IsNull(matches[1].Translation);
            Assert.AreEqual("W sprawie lalek z Ellie…", matches[2].Translation);
        }

        [TestMethod]
        public void ReadBetweenTwoAnswersOfTheMenu_StaysEnglish_BesideASureAnswer()
        {
            string[] menu = ["I'll go with you.", "Take the silver ring.", "Take the silver pin."];
            AnswerCandidate[] expected = [.. menu.Select((en, i) => new AnswerCandidate(i + 1, en, OptimizedMatcher.NormalizeInput(en, true), Pack[en]))];
            var rows = AnswerRows.Build([new(menu[0], new(60, 0, 200, 30)), new("Take the silver rin", new(60, 80, 230, 30))], [], new Rectangle(0, 0, 600, 300), 30, 0, []);
            var matches = new AnswerMatcher(null, ["Player"], Pack, new OptimizedMatcher(Pack, "EN")).MatchAll(rows, expected, 30);
            Assert.AreEqual("Pójdę z tobą.", matches[0].Translation);
            Assert.IsNull(matches[1].Translation);
        }

        // The game draws the key or the pad's button beside the answer in hand, and the reader takes it for a letter.
        [TestMethod]
        public void KeyBesideTheChosenAnswer_IsNoPartOfIt()
        {
            using var screen = new Mat(480, 600, MatType.CV_8UC4, new Scalar(60, 50, 40, 255));
            Cv2.PutText(screen, "I'll go with you.", new OpenCvSharp.Point(160, 125), HersheyFonts.HersheySimplex, .8, Scalar.White, 2);
            Assert.IsTrue(AnswerTiles.TryFit(new(600, 480), new(1300, 320), 30, out AnswerTiles tiles));
            TextBlock Box(string text, int left, int right) => new() { Text = text, BoxPoints = [new(left, 100), new(right, 100), new(right, 132), new(left, 132)] };
            var read = new OCRResult();
            read.TextBlocks.AddRange([Box("X", 40, 66), Box("I'll go with you.", 158, 390)]);
            var found = AnswerLine.Find(screen, tiles, read, Matcher(), [], 30);
            Assert.AreEqual("Pójdę z tobą.", found.Single().Match.Translation);
            Assert.IsTrue(found[0].Bounds.Left > 140, "the translation lies on the answer, not on the key");
        }

        // Yanbo's menu in Genshin as the reader gives it: rows nearly touch, and the bubble beside an answer is taken for a letter.
        [TestMethod]
        [DataRow("I'll go with you.", "", "I think he is telling the truth.", 2)]
        [DataRow("@ I'll go with you.", "", "I think he is telling the truth.", 2)]
        [DataRow("I'll go with you.", "e", "I think he is telling the truth.", 2)]
        [DataRow("No.", "", "I think he is telling the truth.", 2)]
        [DataRow("Go with him.", "", "I think he is lying to all of us.", 0)] // perhaps one answer the pack doesn't know
        public void AnswersCloseTogether_AreTwoAnswers(string first, string icon, string second, int answers)
        {
            using var screen = new Mat(480, 700, MatType.CV_8UC4, new Scalar(60, 50, 40, 255));
            Assert.IsTrue(AnswerTiles.TryFit(new(700, 480), new(1300, 480), 40, out AnswerTiles tiles));
            var read = new OCRResult();
            void Box(string text, int left, int top, int width, int height)
            {
                if (text.Length > 2) Cv2.PutText(screen, text, new OpenCvSharp.Point(left + 4, top + height - 12), HersheyFonts.HersheySimplex, .8, Scalar.White, 2);
                read.TextBlocks.Add(new TextBlock { Text = text, BoxPoints = [new(left, top), new(left + width, top), new(left + width, top + height), new(left, top + height)] });
            }
            int middle = second.LastIndexOf(' ', 21);
            Box(first, 140, 100, 260, 54);
            Box(second[..middle], 146, 167, 330, 46);
            Box(second[(middle + 1)..], 144, 204, 220, 46);
            if (icon != "") Box(icon, 90, 182, 50, 44);
            var found = AnswerLine.Find(screen, tiles, read, Matcher(), [], 40);
            Assert.AreEqual(answers, found.Count);
            if (answers == 2) CollectionAssert.AreEqual(new[] { first == "No." ? "Nie." : "Pójdę z tobą.", "Myślę, że on mówi prawdę." }, found.Select(f => f.Match.Translation).ToArray());
        }

        [TestMethod]
        public void ShortAnswerAboveTwoOthers_IsNotSwallowed()
        {
            var rows = AnswerRows.Build([new("No.", new(60, 0, 60, 30)), new("I think he is telling the truth.", new(60, 40, 330, 30)),
                new("I'll go with you.", new(60, 80, 200, 30))], [], new Rectangle(0, 0, 600, 300), 30, 0, []);
            Assert.AreEqual(1, rows.Rows.Count, "they nearly touch");
            CollectionAssert.AreEqual(new[] { "No.", "I think he is telling the truth.", "I'll go with you." }, Matcher().Apart(rows, []).Rows.Select(r => r.Text).ToArray());
        }

        [TestMethod]
        [DataRow("No", 0)]
        [DataRow("e", 1)]
        public void WordBesideAnAnswer_IsNoIcon(string beside, int answers)
        {
            using var screen = new Mat(480, 600, MatType.CV_8UC4, new Scalar(60, 50, 40, 255));
            Cv2.PutText(screen, "I'll go with you.", new OpenCvSharp.Point(160, 125), HersheyFonts.HersheySimplex, .8, Scalar.White, 2);
            Assert.IsTrue(AnswerTiles.TryFit(new(600, 480), new(1300, 320), 30, out AnswerTiles tiles));
            TextBlock Box(string text, int left, int right) => new() { Text = text, BoxPoints = [new(left, 100), new(right, 100), new(right, 132), new(left, 132)] };
            var read = new OCRResult();
            read.TextBlocks.AddRange([Box(beside, 118, 150), Box("I'll go with you.", 158, 390)]);
            Assert.AreEqual(answers, AnswerLine.Find(screen, tiles, read, Matcher(), [], 30).Count, "\"No, I'll go with you\" is another answer");
        }

        // With the whole screen marked the reader shrinks its picture, so the menu's part fills it.
        [TestMethod]
        public void PartOfABigPicture_IsReadLarger()
        {
            Assert.IsTrue(AnswerTiles.TryFit(new(1280, 892), new(2560, 1440), 40, out AnswerTiles whole));
            Assert.IsTrue(whole is { Count: 1, Scale: > 1.4 });
            Assert.IsTrue(AnswerTiles.TryFit(new(1280, 892), new(2048, 418), 40, out AnswerTiles usual));
            Assert.AreEqual(.75, usual.Scale);
        }

        [TestMethod]
        public void AnswerCutByTheEdge_StaysEnglish()
        {
            using var screen = new Mat(480, 600, MatType.CV_8UC4, new Scalar(60, 50, 40, 255));
            Cv2.PutText(screen, "Don't go with him.", new OpenCvSharp.Point(0, 125), HersheyFonts.HersheySimplex, .8, Scalar.White, 2);
            Assert.IsTrue(AnswerTiles.TryFit(new(600, 480), new(1300, 320), 30, out AnswerTiles tiles));
            TextBlock Box(string text, int left, int right) => new() { Text = text, BoxPoints = [new(left, 100), new(right, 100), new(right, 132), new(left, 132)] };
            var read = new OCRResult();
            read.TextBlocks.AddRange([Box("Don't", 0, 72), Box("go with him.", 80, 240)]);
            Assert.AreEqual(0, AnswerLine.Find(screen, tiles, read, Matcher(), [], 30).Count, "\"Go with him.\" is the opposite");
        }

        [TestMethod]
        public void TranslationWithoutRoom_WouldCoverTheNextAnswer()
        {
            using var screen = new Mat(480, 600, MatType.CV_8UC4, new Scalar(60, 50, 40, 255));
            Assert.IsTrue(AnswerTiles.TryFit(new(600, 480), new(1300, 320), 30, out AnswerTiles tiles));
            var read = new OCRResult();
            string[] menu = ["I'll go with you.", "No pack knows this one."];
            for (int i = 0; i < 2; i++)
            {
                int y = 100 + i * 60;
                Cv2.PutText(screen, menu[i], new OpenCvSharp.Point(90, y + 25), HersheyFonts.HersheySimplex, .8, Scalar.White, 2);
                read.TextBlocks.Add(new TextBlock { Text = menu[i], BoxPoints = [new(80, y), new(400, y), new(400, y + 32), new(80, y + 32)] });
            }
            var answer = AnswerLine.Find(screen, tiles, read, Matcher(), [], 30).Single();
            Assert.IsTrue(AnswersView.HasRoom(answer.Menu, answer.Bounds, 60, 480));
            Assert.IsFalse(AnswersView.HasRoom(answer.Menu, answer.Bounds, 120, 480), "the English answer below");
            Assert.IsTrue(AnswersView.HasRoom([answer.Bounds], answer.Bounds, 120, 480), "nothing stands next to it");
        }

        [TestMethod]
        public void Menu_IsFoundInStrips_StaysWhileItStands_AndKeepsTheIcon()
        {
            using var screen = new Mat(480, 600, MatType.CV_8UC4, new Scalar(60, 50, 40, 255));
            string[] answers = ["I'll go with you.", "I think he is telling the truth."];
            int[] tops = [100, 232]; // the second row lies where two strips overlap
            for (int i = 0; i < 2; i++)
            {
                Cv2.Circle(screen, 60, tops[i] + 15, 15, Scalar.White, -1);
                Cv2.PutText(screen, answers[i], new OpenCvSharp.Point(90, tops[i] + 25), HersheyFonts.HersheySimplex, .8, Scalar.White, 2);
            }
            Assert.IsTrue(AnswerTiles.TryFit(new(600, 480), new(1300, 320), 30, out AnswerTiles tiles));
            Assert.AreEqual(2, tiles.Count);

            // The reader finds the shared row in both strips. Its box begins inside the icon.
            var read = new OCRResult();
            for (int strip = 0; strip < 2; strip++)
                for (int i = 0; i < 2; i++)
                {
                    int x = strip * 600, y = tops[i] - strip * tiles.Step;
                    if (y < 0 || y + 32 > 320) continue;
                    read.TextBlocks.Add(new TextBlock { Text = answers[i], BoxPoints = [new(x + 55, y), new(x + 520, y), new(x + 520, y + 32), new(x + 55, y + 32)] });
                }
            var found = AnswerLine.Find(screen, tiles, read, Matcher(), [], 30);
            CollectionAssert.AreEqual(answers, found.Select(f => f.Match.EnText).ToArray());
            Assert.IsTrue(found.All(f => f.Left is > 76 and < 96), "the words begin behind the icon: " + string.Join(", ", found.Select(f => f.Left)));

            Assert.IsTrue(found.All(f => f.StandsIn(screen)));
            Cv2.Rectangle(screen, new Rect(50, tops[1] - 5, 540, 45), new Scalar(60, 50, 40, 255), -1);
            Assert.IsTrue(found[0].StandsIn(screen));
            Assert.IsFalse(found[1].StandsIn(screen), "the game took this answer away");
        }
    }
}
