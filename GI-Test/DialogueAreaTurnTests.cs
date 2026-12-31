using GI_Subtitles.Services.OCR;
using GI_Subtitles.Services.Detection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // A profile from an older version can hold a second dialogue area. A still, blank first area is never read again,
    // so the look at the second one has to be asked for.
    [TestClass]
    public class DialogueAreaTurnTests
    {
        private long _now = 1_000_000;

        private bool Blank(DialogueAreaTurn turn)
        {
            foreach (bool settled in new[] { false, false, true }) turn.ReadNothing(settled);
            return turn.Switch(_now += 500);
        }

        [TestMethod]
        public void ABlankFirstArea_EarnsOneLookAtTheSecond_AfterEveryLine()
        {
            var turn = new DialogueAreaTurn();
            for (int line = 0; line < 3; line++)
            {
                turn.ReadText(ReadOutcome.Matched);
                Assert.IsTrue(Blank(turn) && turn.Second, "the dialogue may have moved");
                Assert.IsTrue(Blank(turn) && !turn.Second, "nothing there either: back");
                Assert.IsFalse(Blank(turn), "two blank areas must not keep the reader busy");
            }
        }

        [TestMethod]
        public void ALineThatComesLaterInTheSecondArea_IsStillFound()
        {
            var turn = new DialogueAreaTurn();
            Blank(turn);
            Blank(turn);
            Assert.IsFalse(turn.Switch(_now + DialogueAreaTurn.LookAgainMs - 1));
            Assert.IsTrue(turn.Switch(_now += DialogueAreaTurn.LookAgainMs) && turn.Second, "the still first area is not read again, so only the clock can ask");
            turn.ReadText(ReadOutcome.Matched);
            Assert.IsTrue(turn.Switch(_now += 2000) && !turn.Second, "check the first area even while the second line stays still");
            turn.ReadText(ReadOutcome.Matched);
            Assert.IsFalse(turn.Switch(_now += 60_000), "a line in the first area wins");
        }

        [TestMethod]
        public void AStaticHudLabelCannotHoldTheSecondArea()
        {
            var turn = new DialogueAreaTurn();
            Blank(turn);
            turn.ReadText(SessionEvidence.Classify("Inventory", "", default, gameUi: true));
            Assert.IsTrue(turn.Switch(_now) && !turn.Second);
            Assert.IsFalse(Blank(turn), "no repeated reads of the same label");
        }

        [TestMethod]
        public void WordsNobodyKnows_AreAskedTwice_ButDoNotHoldTheFirstArea()
        {
            var turn = new DialogueAreaTurn();
            turn.ReadText(ReadOutcome.Unmatched);
            Assert.IsFalse(turn.Switch(_now), "the line may still be typed");
            turn.ReadText(ReadOutcome.Unmatched);
            Assert.IsFalse(turn.Switch(_now += 1000));
            Assert.IsTrue(turn.Switch(_now += DialogueAreaTurn.LookAtNewTextMs) && turn.Second, "a menu that stays is not read again, so only the clock can ask");
            Assert.IsTrue(Blank(turn) && !turn.Second);
            turn.ReadText(ReadOutcome.Unmatched);
            Assert.IsFalse(turn.Switch(_now));
            Assert.IsFalse(turn.Switch(_now += DialogueAreaTurn.LookAtNewTextMs), "the second area was blank: no hurry");
            Assert.IsTrue(turn.Switch(_now += DialogueAreaTurn.LookAgainMs) && turn.Second);
        }

        [TestMethod]
        public void AShortLineInTheSecondArea_IsNotMissedBetweenLooks()
        {
            const int pixels = 800 * 150, line = 6000;
            var turn = new DialogueAreaTurn();
            Blank(turn);
            Blank(turn);
            long nextLook = _now + DialogueAreaTurn.LookAgainMs;
            Assert.IsTrue(turn.WantsGlance(_now += 100));
            turn.Glanced(_now, 300, pixels);
            Assert.IsTrue(turn.WantsGlance(_now += 1900));
            turn.Glanced(_now, 320, pixels);
            Assert.IsFalse(turn.Switch(_now), "a few stray pixels are no line");
            Assert.IsTrue(turn.WantsGlance(_now += 500));
            turn.Glanced(_now, line, pixels);
            Assert.IsTrue(_now < nextLook);
            Assert.IsTrue(turn.Switch(_now) && turn.Second);
            Assert.IsTrue(Blank(turn) && !turn.Second);
            Assert.IsTrue(turn.WantsGlance(_now += 100));
            turn.Glanced(_now, line, pixels);
            Assert.IsFalse(turn.Switch(_now += 2000), "the same picture was just read as blank");
        }

        [TestMethod]
        public void LinesInTheSecondArea_KeepItUntilItGoesBlank()
        {
            var turn = new DialogueAreaTurn();
            Blank(turn);
            turn.ReadText(ReadOutcome.Matched);
            Assert.IsFalse(turn.Switch(_now));
            Assert.IsTrue(turn.Second);
            Assert.IsTrue(turn.Switch(_now += 2000) && !turn.Second);
            turn.ReadNothing(settled: false);
            Assert.IsTrue(turn.Switch(_now) && turn.Second, "return to the dialogue without waiting for empty retries");
            Assert.IsTrue(Blank(turn) && !turn.Second);
        }
    }
}
