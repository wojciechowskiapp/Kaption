using System;
using GI_Subtitles.Services.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class LineClockTests
    {
        private static readonly DateTime Start = new(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);
        private readonly LineClock _clock = new();
        private static DateTime At(int ms) => Start.AddMilliseconds(ms);
        private void Changed(int ms) => _clock.Tick(reading: false, changedVsPrevious: true, changedVsRead: true, At(ms));
        private void Same(int ms) => _clock.Tick(reading: false, changedVsPrevious: false, changedVsRead: false, At(ms));
        private void WhileReading(int ms, bool changed) => _clock.Tick(reading: true, changed, true, At(ms));
        private void Read(string text)
        {
            _clock.ReadStarted(known: true);
            _clock.ReadFinished(text);
        }

        [TestMethod]
        public void ALineReadWhileItIsTyped_CountsFromItsFirstLetter()
        {
            Changed(0); Read("The wi");
            Changed(400); Read("The wind is ris");
            Changed(900); Read("The wind is rising.");
            Assert.AreEqual(1500, _clock.Shown(At(1500)));
            Changed(1600); Read("The wind is rising.");
            Assert.IsNull(_clock.Shown(At(1700)), "shown again: it has no start of its own");
        }

        [TestMethod]
        public void TheNextLineCountsFromItsOwnChange_AlsoAfterAMiss()
        {
            Changed(0); Read("Nobody translated this one.");
            Same(5000);
            Changed(20_000); Read("Another line.");
            Assert.AreEqual(700, _clock.Shown(At(20_700)));
        }

        [TestMethod]
        public void ALineThatCameWhileTheReaderWasBusy_CountsFromThen()
        {
            Changed(0);
            _clock.ReadStarted(known: true);
            WhileReading(100, false); WhileReading(300, true); WhileReading(600, true);
            _clock.ReadFinished("First line here.");
            Changed(2000); Read("Second line here.");
            Assert.AreEqual(3200, _clock.Shown(At(3500)));
        }

        [TestMethod]
        public void AReadThatTimedOut_IsPartOfTheWait()
        {
            Changed(0);
            _clock.ReadStarted(known: true);
            _clock.ReadFailed();
            Changed(15_000); Read("A line at last.");
            Assert.AreEqual(16_000, _clock.Shown(At(16_000)));

            // A line still fading in reads as nothing; the same picture is read again.
            Changed(20_000); Read("");
            _clock.ReadFailed();
            Changed(20_400); Read("It was fading in.");
            Assert.AreEqual(900, _clock.Shown(At(20_900)));
        }

        [TestMethod]
        public void AForcedReadOfANewLine_SaysNothing_AndAnEmptyPictureEndsALine()
        {
            Changed(0);
            _clock.ReadStarted(known: false);
            _clock.ReadFinished("Asked for by hand.");
            Assert.IsNull(_clock.Shown(At(900)));
            Changed(1000); Read("Waiting line.");
            Changed(2000); Read("");
            Changed(9000); Read("Waiting line.");
            Assert.AreEqual(500, _clock.Shown(At(9500)));
        }
    }
}
