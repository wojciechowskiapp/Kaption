using System.IO;
using System.Linq;
using System.Text.Json;
using GI_Subtitles.Services.Capture;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // Fixtures/overlay-own-line-reads.json contains benchmark OCR of Kaption's own panel.
    // Recognize it without mistaking English game text for the overlay.
    [TestClass]
    public class SelfReadTests
    {
        private sealed record Pair(string Shown, string Read);

        private static (string English, Pair[] Own) Load()
        {
            string path = Path.Combine(RenderTestKit.RepoRoot(), "GI-Test", "Fixtures", "overlay-own-line-reads.json");
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            Pair[] own = doc.RootElement.GetProperty("ownLines").EnumerateArray()
                .Select(p => new Pair(p.GetProperty("shown").GetString(), p.GetProperty("read").GetString())).ToArray();
            return (doc.RootElement.GetProperty("englishRead").GetString(), own);
        }

        private static int Letters(string s) => s.Count(char.IsLetterOrDigit);

        [TestMethod]
        public void TheAppsOwnLineReadBack_LooksLikeTheLineOnScreen()
        {
            var (english, own) = Load();
            Pair[] longEnough = own.Where(p => Letters(p.Shown) >= SelfRead.MinLetters).ToArray();
            Assert.IsTrue(longEnough.Length >= 6, "the fixture has lines long enough to judge");
            foreach (Pair p in longEnough)
                Assert.IsTrue(SelfRead.Looks(p.Read, p.Shown, english), $"read back: \"{p.Read}\" for \"{p.Shown}\"");
        }

        [TestMethod]
        public void TheGamesEnglish_NeverLooksLikeThePolishLine()
        {
            var (english, own) = Load();
            foreach (Pair p in own)
                Assert.IsFalse(SelfRead.Looks(english, p.Shown, english), $"the English read against \"{p.Shown}\"");
        }

        [TestMethod]
        public void AShortLine_IsNeverEvidence()
        {
            var (english, own) = Load();
            Pair brief = own.Single(p => Letters(p.Shown) < SelfRead.MinLetters);
            Assert.IsFalse(SelfRead.Looks(brief.Read, brief.Shown, english), "a few letters match too much by chance");
        }

        [TestMethod]
        public void ALineThatIsLikeItsSource_IsNeverEvidence()
        {
            // Names and untranslated lines can legitimately match the game verbatim.
            const string untranslated = "Adventurers' Guild, Mondstadt branch.";
            Assert.IsFalse(SelfRead.Looks(untranslated, untranslated, untranslated));
            Assert.IsFalse(SelfRead.Looks("Adventurers Guild, Mondstadt branch", untranslated, "Adventurers' Guild, Mondstadt branch"));
        }

        [TestMethod]
        public void WithoutTheSourceRead_NothingIsEvidence()
        {
            var (_, own) = Load();
            Pair p = own[0];
            Assert.IsFalse(SelfRead.Looks(p.Read, p.Shown, null), "a predicted line has no read it came from");
            Assert.IsFalse(SelfRead.Looks(p.Read, p.Shown, ""));
            Assert.IsFalse(SelfRead.Looks("", p.Shown, "anything"));
            Assert.IsFalse(SelfRead.Looks(p.Read, "", "anything"));
        }

        [TestMethod]
        public void AnOwnLineWithMoreReadAfterIt_IsStillThatLine()
        {
            var (english, own) = Load();
            Pair p = own[0];
            Assert.IsTrue(SelfRead.Looks(p.Shown + " 1. Tak, chodźmy. 2. Nie, zostańmy tutaj jeszcze chwilę.", p.Shown, english), "the answers read after the line");
            Assert.IsTrue(SelfRead.Looks(p.Read + " 1. Tak, chodźmy. 2. Nie, zostańmy tutaj jeszcze chwilę.", p.Shown, english), "the name before it and the answers after it");
        }

        // Only a read of the game says where a line came from. Without that nothing can be told apart.
        [TestMethod]
        public void TheLinesSource_IsTheGamesRead_AndStaysWhileTheLineStays()
        {
            var (english, own) = Load();
            var tripwire = new SelfReadTripwire();
            tripwire.LineDecided("", readGaveTheLine: false, lineChanged: true);
            Assert.IsFalse(tripwire.IsOwnLine(own[0].Read, own[0].Shown), "a predicted line that nothing confirmed yet");
            tripwire.LineDecided(english, readGaveTheLine: true, lineChanged: false);
            Assert.IsTrue(tripwire.IsOwnLine(own[0].Read, own[0].Shown), "the game confirmed it");
            tripwire.LineDecided(own[0].Read, readGaveTheLine: true, lineChanged: false);
            tripwire.LineDecided("", readGaveTheLine: false, lineChanged: false);
            Assert.IsTrue(tripwire.IsOwnLine(own[0].Read, own[0].Shown), "a later read of the same line does not become its source");
            Assert.IsFalse(tripwire.IsOwnLine(english, own[0].Shown), "the game's own line");
        }
    }
}
