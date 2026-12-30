using GI_Subtitles.Services.OCR;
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
                turn.ReadLine();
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
            turn.ReadLine();
            Assert.IsFalse(turn.Switch(_now += 60_000));
            Assert.IsTrue(turn.Second);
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
            turn.ReadLine();
            Assert.IsFalse(turn.Switch(_now));
            Assert.IsTrue(turn.Second);
            Assert.IsTrue(Blank(turn) && !turn.Second);
        }
    }
}
