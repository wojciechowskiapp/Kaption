using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using GI_Subtitles.Models;
using GI_Subtitles.Services.OCR.Classification;
using GI_Subtitles.Services.Rendering;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;

namespace GI_Test
{
    // A translation lying on the dialogue replaces the game's text: one that jumps with every line, covers the speaker or blacks out the scene is unusable.
    [TestClass]
    public class DialogueSpotTests
    {
        private const string Line = "Forgive my candour, but... do you already have a course of action in mind?";
        private const string Other = "As perceptive as ever, Danica. You have a gift...";
        private const string Long = "In the fight against the Rulers of Life and Death I confirmed that six Gnoses can strengthen my Cryo power enough to touch time and space.";
        private const float AreaWidth = 1500, Middle = 750, Row = 40, Top = 90;

        private static TextBlockInfo Block(string text, float left, float top, float width, float height = Row) =>
            new() { Text = text, BoundingRect = new RectangleF(left, top, width, height) };

        // The game lays a row out in full and uncovers it from the left.
        private static TextBlockInfo Typed(string row, int letters, float top, float middle = Middle, float size = 1)
        {
            float wide = row.Length * 15 * size;
            return Block(row[..letters], middle - wide / 2, top, wide * letters / row.Length, Row * size);
        }

        private static DetectedTextResult Read(params TextBlockInfo[] rows) =>
            new() { NpcBlocks = [Block("Danica", Middle - 70, Top - 50, 140)], DialogueBlocks = rows.ToList() };

        // "Playing" and a level counter in the read area hid which line it was until most of it was typed.
        [TestMethod]
        public void WordsOfTheGameBesideTheLine_AreNotReadAsPartOfIt()
        {
            string Text(params TextBlockInfo[] rows) => Read(rows).WithoutStrayWords((int)AreaWidth).DialogueText;
            TextBlockInfo playing = Block("Playir", 40, Top + 200, 110), level = Block("Lv.95", 1400, Top + 30, 80);

            Assert.AreEqual("Yet it respon", Text(Typed("Yet it responded only to you. I suspect it has something", 13, Top), level, playing));
            Assert.AreEqual("Paimon did not go with you, because she was not feeling\nwell.",
                Text(Block("Paimon did not go with you, because she was not feeling", 350, Top, 800), Block("well.", 710, Top + 52, 80), playing));
            Assert.AreEqual("Yes.\nWhat do you mean by that?", Text(Block("Yes.", 720, Top, 60), Block("What do you mean by that?", 1100, Top - 80, 380)),
                "an answer to choose is not the line");
            Assert.AreEqual("As perce\nStreetwise Rhapsody", Text(Typed(Other, 8, Top), Block("Streetwise Rhapsody", 10, 280, 300)),
                "the line can be the short one while it is typed");
            Assert.AreEqual("Is anyone still outside\nwaiting\nfor you", Text(Block("Is anyone still outside", 300, Top, 280), Block("waiting", 595, Top, 170),
                Block("for you", 780, Top, 120), Block("Skip", 1400, 10, 60, 30)), "pieces of one row");
            Assert.AreEqual("Is anyone still outside waiting for you\nhere?", Text(Block("Is anyone still outside waiting for you", 440, Top, 620),
                Block("here?", 400, Top + 52, 100), Block("Auto", 400, Top + 130, 80), Block("Lv.90", 1250, Top, 80), Block("Traveler", 1340, Top, 120)),
                "a button near the last word and a row of counters");
            Assert.AreEqual("Yes.\nPlayir", Text(Block("Yes.", 720, Top, 60), playing), "too little to tell the line by");
        }

        // Reads can hold anything: half a line, specks, a name in the wrong place. A size below zero stops the drawing of the subtitle.
        [TestMethod]
        public void NoRead_LeavesAPlaceWithoutASize()
        {
            string[] lines = [Line, Other, Long, "Yes.", "...", "I", "What?!"];
            for (int seed = 0; seed < 1500; seed++)
            {
                var random = new Random(seed);
                var spot = new DialogueSpot { NameBeside = seed % 2 == 0 };
                for (int step = 0; step < 12; step++)
                {
                    string line = lines[random.Next(lines.Length)], shown = random.Next(2) == 0 ? line : line[..random.Next(1, line.Length + 1)];
                    float row = random.Next(12, 90), top = random.Next(-10, 700);
                    int cut = random.Next(shown.Length);
                    TextBlockInfo At(string text, int i) => Block(text, random.Next(0, 300), top + i * row * 1.3f,
                        random.Next(6) == 0 ? random.Next(3) : text.Length * row * .45f, row * (.8f + random.NextSingle() * .4f));
                    var read = new DetectedTextResult { DialogueBlocks = [At(shown[..cut], 0), At(shown[cut..], 1)],
                        NpcBlocks = random.Next(3) == 0 ? [] : [Block("Danica", random.Next(1200), top - row * random.NextSingle() * 3, 140, row)] };
                    spot.Take(read, line, AreaWidth);
                    if (!spot.Known) continue;
                    double width = spot.NameBeside ? spot.Right - spot.Left : spot.Half;
                    Assert.IsTrue(width >= 0 && spot.Bottom > spot.FirstRow && spot.Ceiling <= spot.FirstRow && spot.Body.All(b => b is { Width: > 0, Height: > 0 }),
                        $"seed {seed}, step {step}: width {width}, rows {string.Join("; ", spot.Body)}");
                }
            }
        }

        // KAPTION-DESKTOP-J: a row above the old line's limit got a negative height, and drawing the subtitle threw.
        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void ALineThatStartsHigherOnTheScreen_IsCovered(bool nameBeside)
        {
            DetectedTextResult At(string line, int letters, float top) => new() { DialogueBlocks = [Typed(line, letters, top)] };
            foreach (int letters in new[] { 12, Other.Length })
            {
                var spot = new DialogueSpot { NameBeside = nameBeside };
                spot.Take(At(Line, Line.Length, 600), Line, AreaWidth);
                spot.Take(At(Other, letters, Top), Other, AreaWidth);
                Assert.IsTrue(spot.Body.All(b => b is { Width: > 0, Height: > 0 }), string.Join("; ", spot.Body));
                using var frame = new Mat(800, (int)AreaWidth, MatType.CV_8UC3, Scalar.Gray);
                new ScenePatch().Read(frame, spot);

                // A still picture is not read again, so a whole line has to be right at once.
                if (letters < Other.Length) spot.Take(At(Other, letters, Top), Other, AreaWidth);
                Assert.AreEqual(Top + 20, spot.FirstRow, 1);
                Assert.IsTrue(spot.Body.Any(b => b.Contains((int)Middle - 200, (int)Top + 20)), string.Join("; ", spot.Body));
            }
        }

        [TestMethod]
        public void TheTextStandsStill_WhileTheGameTypesAndGoesOnToTheNextLine()
        {
            var spot = new DialogueSpot();
            var places = new List<(double, double, double)>();
            void Take(string english, params TextBlockInfo[] rows)
            {
                spot.Take(Read(rows), english, AreaWidth);
                places.Add((spot.Centre, spot.FirstRow, spot.RowHeight));
            }
            foreach (int letters in new[] { 12, 30, 55, Line.Length }) Take(Line, Typed(Line, letters, Top + letters % 3));
            foreach (int letters in new[] { 8, Other.Length }) Take(Other, Typed(Other, letters, Top - 2));
            string first = Long[..78], second = Long[79..];
            Take(Long, Typed(first, 20, Top));
            Take(Long, Typed(first, first.Length, Top), Typed(second, 9, Top + 52));
            Take(Long, Typed(first, first.Length, Top), Typed(second, second.Length, Top + 52));
            Take("Wait!", Typed("Wait!", 5, Top + 3));
            Assert.AreEqual(1, places.Distinct().Count(), string.Join("; ", places));
            Assert.AreEqual(Middle, spot.Centre, 1);
        }

        // The place is kept, so the tops of a line that stands a little higher looked out above the panel.
        [TestMethod]
        public void ALineALittleHigherIsCoveredToItsTop_WithoutMovingTheTranslation()
        {
            var spot = new DialogueSpot();
            void Take(string english, float top) => spot.Take(new DetectedTextResult
            {
                NpcBlocks = [Block("Danica", Middle - 70, top - 50, 140)], DialogueBlocks = [Typed(english, english.Length, top)],
            }, english, AreaWidth);
            Take(Line, Top);
            double place = spot.FirstRow;
            Take(Other, Top - 14);
            Assert.AreEqual(place, spot.FirstRow);
            Assert.IsTrue(spot.Top < Top - 14 && spot.Ceiling <= spot.Top, $"from {spot.Top}, not above {spot.Ceiling}");
            Take(Line, Top);
            Assert.IsTrue(spot.Top > Top - 14, "and only as long as that line stands there");
        }

        [TestMethod]
        public void AWideLineIsCoveredAtOnce_AlsoWhileItsPlaceWaitsForASecondRead()
        {
            var spot = new DialogueSpot();
            spot.Take(Read(Typed("Wait!", 5, Top)), "Wait!", AreaWidth);
            string first = Long[..78], second = Long[79..];
            Assert.IsTrue(spot.Take(Read(Typed(first, first.Length, Top + 24), Typed(second, second.Length, Top + 76)), Long, AreaWidth));
            Assert.AreEqual(Top + Row / 2, spot.FirstRow, 1, "one read moves nothing");
            Assert.AreEqual(2, spot.Rows);
            Assert.AreEqual(first.Length * 15 / 2.0, spot.Half, 2);
            Assert.IsTrue(spot.Bottom >= Top + 76 + Row, $"ends at {spot.Bottom}");
        }

        [TestMethod]
        public void AButtonAboveTheDialogueDoesNotDrawTheTranslationToIt()
        {
            var spot = new DialogueSpot();
            spot.Take(Read(Block("A", 300, 5, 30), Typed(Line, Line.Length, 200)), Line, AreaWidth);
            Assert.AreEqual(200 + Row / 2, spot.FirstRow, 1);
        }

        [TestMethod]
        public void AShortLineWithThePlayersNameIsCovered()
        {
            var spot = new DialogueSpot();
            spot.Take(Read(Typed("Lumine, look out!", 17, Top)), "{NICKNAME}, look out!", AreaWidth);
            Assert.IsTrue(spot.Known);
            Assert.AreEqual(17 * 15 / 2.0, spot.Half, 2);
        }

        [TestMethod]
        [DataRow("A", 30)]
        [DataRow("Perceptive", 150)]
        [DataRow("As per", 90)]
        public void AButtonOrAnAnswerBesideTheDialogue_DoesNotStretchTheTranslation(string button, int width)
        {
            var spot = new DialogueSpot();
            foreach (int letters in new[] { 8, Other.Length })
                spot.Take(Read(Typed(Other, letters, Top), Block(button, 1330, Top, width)), Other, AreaWidth);
            Assert.AreEqual(Other.Length * 15 / 2.0, spot.Half, 2);
        }

        [TestMethod]
        public void AMisreadLastWordIsStillCovered()
        {
            const string first = "I will be waiting for you outside the city gates,";
            var spot = new DialogueSpot();
            spot.Take(Read(Typed(first, first.Length, Top), Typed("frlend.", 7, Top + 52)), first + " friend.", AreaWidth);
            Assert.AreEqual(2, spot.Rows);
        }

        [TestMethod]
        public void TheWholeLineIsCoveredFromItsFirstLetters()
        {
            var spot = new DialogueSpot();
            spot.Take(Read(Typed(Line, 12, Top)), Line, AreaWidth);
            Assert.AreEqual(Line.Length * 15 / 2.0, spot.Half, 2, "as wide as the row will be");
            Assert.AreEqual(1, spot.Rows);
            spot.Take(Read(Typed(Long[..78], 20, Top)), Long, AreaWidth);
            Assert.AreEqual(2, spot.Rows, "the row still to come counts");
        }

        [TestMethod]
        public void OtherWordsInTheArea_AreNotTheLine()
        {
            var spot = new DialogueSpot();
            spot.Take(Read(Typed(Line, Line.Length, Top), Block("GODZINA ZERO", 1230, Top + 5, 260), Block("SCHUCHARDT", 1200, Top + 120, 280, 44),
                Block("Streetwise Rhapsody", 10, Top + 190, 220, 24)), Line, AreaWidth);
            Assert.AreEqual((1, Middle, Top + Row / 2), (spot.Rows, (float)spot.Centre, (float)spot.FirstRow));
            Assert.AreEqual(Line.Length * 15 / 2.0, spot.Half, 2);
            var before = (spot.Centre, spot.FirstRow, spot.RowHeight, spot.Half);
            spot.Take(Read(Block("Skip", 1400, 10, 60, 30)), Line, AreaWidth);
            Assert.AreEqual(before, (spot.Centre, spot.FirstRow, spot.RowHeight, spot.Half), "a read without the line moves nothing");
        }

        [TestMethod]
        public void AWindowOfAnotherSize_MovesItOnce_AndAStrayReadDoesNot()
        {
            var spot = new DialogueSpot();
            spot.Take(Read(Typed(Line, Line.Length, Top)), Line, AreaWidth);
            spot.Take(Read(Typed(Line, Line.Length, Top + 52)), Line, AreaWidth);
            Assert.AreEqual(Top + Row / 2, spot.FirstRow, 1, "one read elsewhere is not enough");
            spot.Take(Read(Typed(Line, Line.Length, Top)), Line, AreaWidth);
            for (int i = 0; i < 2; i++) spot.Take(Read(Typed(Line, Line.Length, 30, 520, 0.7f)), Line, AreaWidth);
            Assert.AreEqual((520, 30 + Row * 0.7 / 2), (Math.Round(spot.Centre), Math.Round(spot.FirstRow)));
            Assert.AreEqual(Row * 0.7, spot.RowHeight, 1);
        }

        [TestMethod]
        public void ALineFarBelow_IsFollowed_AlsoWhenItsFirstWordIsTheMissingName()
        {
            var spot = new DialogueSpot();
            spot.Take(Read(Typed(Line, Line.Length, Top)), Line, AreaWidth);
            for (int i = 0; i < 2; i++) spot.Take(Read(Typed("Michel, wait for me!", 20, Top + 160)), "{NICKNAME}, wait for me!", AreaWidth);
            Assert.AreEqual(Top + 160 + Row / 2, spot.FirstRow, 1);
        }

        // Without a name over the line, half a line does not say where its middle is.
        [TestMethod]
        public void AReadAreaBesideTheMiddle_IsCorrectedWithTheNextLine()
        {
            var spot = new DialogueSpot();
            DetectedTextResult Nameless(params TextBlockInfo[] rows) => new() { DialogueBlocks = rows.ToList() };
            spot.Take(Nameless(Typed(Line, 20, Top, 600)), Line, AreaWidth);
            double first = spot.Centre;
            spot.Take(Nameless(Typed(Line, Line.Length, Top, 600)), Line, AreaWidth);
            Assert.AreEqual(first, spot.Centre, "the line on the screen does not move");
            spot.Take(Nameless(Typed(Other, 10, Top, 600)), Other, AreaWidth);
            Assert.AreEqual(600, spot.Centre, 1);
        }

        [TestMethod]
        public void TheSpeakerStaysVisible()
        {
            var spot = new DialogueSpot();
            spot.Take(Read(Typed(Line, Line.Length, Top)), Line, AreaWidth);
            Assert.IsTrue(spot.Ceiling >= Top - 50 + Row, $"nothing above {spot.Ceiling}: the name ends at {Top - 50 + Row}");
            spot.Take(new DetectedTextResult { DialogueBlocks = [Typed(Other, 9, Top)] }, Other, AreaWidth);
            Assert.IsTrue(spot.Ceiling >= Top - 50 + Row, "also where the name was not read this time");
        }

        // The colon stands just before the column shared by all rows.
        private const float NameEnd = 300;

        [TestMethod]
        public void AJoinedReadKeepsTheColonClearFromTheFirstLetterToTheLast()
        {
            const string line = "Will you wait here until I return?";
            using var frame = new Mat(100, 800, MatType.CV_8UC3, Scalar.Black);
            Cv2.Rectangle(frame, new OpenCvSharp.Rect(40, 10, 249, 30), new Scalar(110, 211, 250), -1);
            Cv2.Rectangle(frame, new OpenCvSharp.Rect(296, 18, 4, 20), new Scalar(110, 211, 250), -1);
            var spot = new DialogueSpot { NameBeside = true };
            double? start = null;
            foreach (int letters in new[] { 8, 18, line.Length })
            {
                int right = 314 + letters * 12;
                Cv2.Rectangle(frame, new OpenCvSharp.Rect(314, 10, right - 314, 30), Scalar.White, -1);
                var read = InlineSpeakerClassifier.Instance.Classify(frame, [new()
                {
                    Text = "Hugin | Partner: " + line[..letters],
                    BoxPoints = [new(40, 5), new(right, 5), new(right, 45), new(40, 45)]
                }]);
                spot.Take(read, line, frame.Width);
                Assert.IsTrue(spot.Left is >= 300 and <= 314, $"the last gold pixel and the first white one are on opposite sides of {spot.Left}");
                start ??= spot.Left;
                Assert.AreEqual(start.Value, spot.Left);
            }
        }

        private static DialogueSpot TakeBeside(DialogueSpot spot, string english, TextBlockInfo[] names, params TextBlockInfo[] rows)
        {
            spot ??= new DialogueSpot { NameBeside = true };
            spot.Take(new DetectedTextResult { NpcBlocks = names.ToList(), DialogueBlocks = rows.ToList() }, english, AreaWidth);
            return spot;
        }

        [TestMethod]
        public void ANameBeforeTheLine_StaysVisible_AndTheTextStandsStill()
        {
            string first = Long[..70], second = Long[71..];
            TextBlockInfo[] name = [Block("Laurel | Captain:", NameEnd - 200, Top, 200)];
            DialogueSpot spot = null;
            var places = new List<(double, double, int)>();
            // Narrow letters make the first guess of the width too small, wide ones too large.
            foreach (var (letters, width) in new[] { (12, 13f), (40, 16f), (first.Length, 15f) })
            {
                spot = TakeBeside(spot, Long, name, Block(first[..letters], NameEnd, Top, letters * width));
                places.Add((spot.Left, spot.Right, spot.Rows));
            }
            spot = TakeBeside(spot, Long, name, Block(first, NameEnd, Top, first.Length * 15), Block(second, NameEnd, Top + 52, second.Length * 15));
            places.Add((spot.Left, spot.Right, spot.Rows));
            Assert.AreEqual(1, places.Distinct().Count(), string.Join("; ", places));
            Assert.AreEqual(2, spot.Rows, "the panel has the room for the second row from the start");
            Assert.IsTrue(spot.Left >= NameEnd, "even the colon stays clear");
            Assert.IsTrue(spot.Right >= NameEnd + first.Length * 15, $"ends at {spot.Right}");

            TakeBeside(spot, "Wait!", [Block("Old Tom:", 120, Top, 100)], Block("Wait!", 220, Top, 75));
            Assert.AreEqual(220, spot.Left, 1, "a shorter name, an earlier start");
            Assert.IsTrue(spot.Right < 400, $"a short line does not keep the long one's width: {spot.Right}");
        }

        [TestMethod]
        public void ALowerRowThatStartsFurtherLeft_IsCoveredFromItsFirstLetter()
        {
            string first = Long[..70], second = Long[71..];
            TextBlockInfo[] name = [Block("Laurel | Captain:", NameEnd - 200, Top, 200)];
            var spot = TakeBeside(null, Long, name, Block(first[..12], NameEnd, Top, 180));
            double left = spot.Left;
            foreach (int letters in new[] { 6, second.Length })
            {
                spot = TakeBeside(spot, Long, name, Block(first, NameEnd, Top, first.Length * 15), Block(second[..letters], NameEnd - 18, Top + 52, letters * 15));
                Assert.IsTrue(spot.Body.Any(b => b.Contains((int)NameEnd - 17, (int)Top + 70)), $"{letters} letters of the second row");
                Assert.IsFalse(spot.Body.Any(b => b.Contains((int)NameEnd - 17, (int)Top + 20)), "the colon stays clear");
            }
            Assert.AreEqual(left, spot.Left, "the translation does not move");
        }

        // Reads of a line that stands on the screen differ by a few pixels, and one can miss a row.
        [TestMethod]
        public void AFinishedLine_KeepsEveryRowCovered_AndTheCoverSettles()
        {
            string first = Long[..70], second = Long[71..];
            var spot = new DialogueSpot();
            void Take(params TextBlockInfo[] rows) { spot.Take(Read(rows), Long, AreaWidth); spot.RememberExtent(AreaWidth, Top + 200); }
            TextBlockInfo Row1(float left = 0, float right = 0) => Block(first, 300 + left, Top, 1050 + right - left);
            TextBlockInfo row2 = Block(second, 500, Top + 52, 600);
            Take(Row1(), row2);
            Take(Row1(right: 14));
            Assert.IsTrue(spot.Body.Any(b => b.Contains(800, (int)Top + 70)), "a read without the second row uncovers nothing");
            Take(Row1(left: -14), row2);
            var settled = spot.Body;
            for (int i = 0; i < 4; i++) Take(i % 2 == 0 ? Row1(right: 14) : Row1(left: -14), row2);
            Assert.AreSame(settled, spot.Body);
        }

        [TestMethod]
        public void ALongPlayerName_IsCoveredToTheLastLetter()
        {
            const string shown = "Bartholomew the Third, wait for me by the gate.";
            var spot = new DialogueSpot();
            int changes = 0;
            for (int letters = 20; letters <= shown.Length; letters++)
            {
                var cover = spot.Body;
                spot.Take(Read(Typed(shown, letters, Top)), "{NICKNAME}, wait for me by the gate.", AreaWidth);
                spot.RememberExtent(AreaWidth, Top + 200); // a wide translation
                if (letters > 20 && cover != spot.Body) changes++;
            }
            Assert.IsTrue(changes <= 4, $"the last letters move the cover {changes} times");
            var last = Typed(shown, shown.Length, Top);
            spot.Take(Read(last), "{NICKNAME}, wait for me by the gate.", AreaWidth);
            Assert.IsTrue(spot.Body.Any(b => b.Right >= last.BoundingRect.Right), string.Join("; ", spot.Body));
        }

        [TestMethod]
        public void ARowMoreThanExpected_IsCovered_AlsoUnderATallerTranslation()
        {
            const string line = "Wait for me by the old harbour gate, will you?";
            TextBlockInfo[] name = [Block("Laurel | Captain:", NameEnd - 200, Top, 200)];
            var spot = TakeBeside(null, line, name, Block(line[..12], NameEnd, Top, 180));
            Assert.AreEqual(1, spot.Rows);
            spot.RememberExtent(AreaWidth, Top + 160); // the translation needs three rows
            spot = TakeBeside(spot, line, name, Block(line[..36], NameEnd, Top, 540), Block(line[37..41], NameEnd, Top + 52, 60));
            Assert.IsTrue(spot.Body.Any(b => b.Contains((int)NameEnd + 30, (int)Top + 80)));
        }

        [TestMethod]
        public void AShortLineWithANameBeforeIt_KeepsItsWidthWhileTheGameTypes()
        {
            TextBlockInfo[] name = [Block("Laurel:", NameEnd - 90, Top, 90)];
            DialogueSpot spot = null;
            var ends = new List<double>();
            foreach (var (letters, width) in new[] { (8, 16f), (20, 14f), (33, 15.5f), (Other.Length, 15f) })
                ends.Add((spot = TakeBeside(spot, Other, name, Block(Other[..letters], NameEnd, Top, letters * width))).Right);
            Assert.AreEqual(1, ends.Distinct().Count(), string.Join("; ", ends));
        }

        [TestMethod]
        [DataRow("Emily")]
        [DataRow("Team Leader:")]
        [DataRow("Emily, Team Leader:")]
        [DataRow("")]
        public void ANameAndARoleReadApart_BothStayVisible_AlsoWhenOneIsMissingFromARead(string seen)
        {
            TextBlockInfo[] all = [Block("Emily", 455, Top, 77), Block("Team Leader:", 533, Top, 161)];
            var line = Block("...No.", 694, Top, 75);
            var spot = TakeBeside(null, "...No.", all.Where(b => seen.Contains(b.Text)).ToArray(), line);
            Assert.AreEqual(694, spot.Left, 1);
            TakeBeside(spot, "...No.", all, line);
            Assert.AreEqual(694, spot.Left, 1);
            Assert.IsTrue(spot.Right is >= 769 and < 900, $"ends at {spot.Right}");
        }

        [TestMethod]
        public void InAGameWithTheNameAbove_AWordBesideTheLineChangesNothing()
        {
            DialogueSpot plain = new(), stray = new();
            plain.Take(Read(Typed(Line, Line.Length, Top)), Line, AreaWidth);
            var read = Read(Typed(Line, Line.Length, Top));
            read.NpcBlocks.Add(Block("Forgive", (float)(Middle - Line.Length * 7.5 - 110), Top, 100));
            stray.Take(read, Line, AreaWidth);
            Assert.AreEqual((plain.Centre, plain.Half, plain.Rows, plain.Ceiling), (stray.Centre, stray.Half, stray.Rows, stray.Ceiling));
        }

        [TestMethod]
        public void AShortLineWithThePlayersName_IsFoundOnTheScreen()
        {
            var spot = new DialogueSpot { Placeholders = ["Player Name"] };
            Assert.IsTrue(spot.Take(new DetectedTextResult { DialogueBlocks = [Block("Goodbye, Alex.", 500, Top, 200)] }, "Goodbye, Player Name.", AreaWidth));
            Assert.AreEqual("Goodbye, Player Name.", spot.English);
        }

        [TestMethod]
        public void BetweenReads_NewLettersStayHidden_ThenTheGapsShowTheLiveGame()
        {
            RenderTestKit.RunSta(() =>
            {
                var spot = new DialogueSpot();
                var patch = new ScenePatch();
                using var frame = new Mat(200, (int)AreaWidth, MatType.CV_8UC4, new Scalar(90, 60, 30, 255));
                const string words = "Welcome home";
                void Word(int start)
                {
                    for (int x = start; x < start + 60; x += 12)
                        Cv2.Rectangle(frame, new OpenCvSharp.Rect(x, 98, 6, 24), Scalar.White, -1);
                }
                byte Alpha(int x, int y)
                {
                    var box = patch.Bounds;
                    if (!box.Contains(x, y)) return 0;
                    var pixel = new byte[4];
                    patch.Picture.CopyPixels(new System.Windows.Int32Rect((x - box.Left) / 2, (y - box.Top) / 2, 1, 1), pixel, 4, 0);
                    return pixel[3];
                }
                Word(665);
                spot.Take(Read(Typed(words, 7, Top)), words, AreaWidth);
                patch.Read(frame, spot);
                Assert.IsTrue(Alpha(806, 110) > 245, "the next word can appear before the next capture");
                Word(775);
                spot.Take(Read(Typed(words, words.Length, Top)), words, AreaWidth);
                patch.Read(frame, spot);
                Assert.IsTrue(Alpha(778, 110) > 245, "letters are covered");
                Assert.AreEqual(0, Alpha(750, 110), "the gap between words stays live");
                Assert.AreEqual(0, Alpha(778, 86), "the speaker's rule above the text stays live");
                Assert.IsFalse(patch.Read(frame, spot), "a stationary picture does not repaint");

                const string ending = "For a long time this was never my highest priority";
                spot.Take(Read(Typed(ending, ending.Length - 1, Top)), ending, AreaWidth);
                patch.Read(frame, spot);
                Assert.IsTrue(Alpha((int)(Middle + ending.Length * 7.5 - 8), 110) > 245, "even a missing final letter still needs protection");
            });
        }

        [TestMethod]
        [DataRow(200, 120, 60, true)]
        [DataRow(250, 240, 245, false)]
        [DataRow(60, 40, 30, true)]
        public void TheBackgroundTakesTheScenesColour_WithoutTheGamesLetters(int blue, int green, int red, bool shadows)
        {
            using var scene = new Mat(200, (int)AreaWidth, MatType.CV_8UC4, new Scalar(blue, green, red, 255));
            using var written = scene.Clone();
            for (int x = 300; x < 1200; x += 18)
            {
                if (shadows) Cv2.Rectangle(written, new OpenCvSharp.Rect(x - 2, 93, 10, 32), new Scalar(0, 0, 0, 255), -1);
                Cv2.Rectangle(written, new OpenCvSharp.Rect(x, 95, 6, 28), new Scalar(255, 255, 255, 255), -1);
            }
            byte[] plain = new byte[SceneBackdrop.Bytes], behind = new byte[SceneBackdrop.Bytes];
            var area = new Rectangle(250, 85, 1000, 150); // reaches below the picture
            SceneBackdrop.Read(scene, area, 3, 0.1, plain);
            SceneBackdrop.Read(written, area, 3, 0.1, behind);
            for (int i = 0; i < behind.Length; i++) Assert.AreEqual(plain[i], behind[i], 3, "the letters and their shadows leave no trace");
            double Linear(byte c) => Math.Pow(c / 255.0, 2.2);
            double light = 0.0722 * Linear(behind[0]) + 0.7152 * Linear(behind[1]) + 0.2126 * Linear(behind[2]);
            Assert.IsTrue(1.05 / (light + 0.05) >= 6.5, "white letters read well on it");
            Assert.IsTrue(behind[0] > behind[2] && behind[0] >= 40, $"and it is the scene's colour, not black: {behind[0]}, {behind[1]}, {behind[2]}");
        }
    }
}
