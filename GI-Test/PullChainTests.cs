using System;
using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Services.Assist.Table;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // Synthetic pages run newest first. T marks the highest rarity, N the second, o any other.
    // A leading digit repeats the following run.
    [TestClass]
    public class PullChainTests
    {
        private static readonly PullRules Rules = new PullRules(PerPage: 5, TopRunMax: 90, NextRunMax: 10, GroupSizes: new[] { 1, 10 }, SignatureTolerance: 25);
        private static readonly DateTime Newest = new DateTime(2026, 12, 1, 21, 4, 0);

        // Rows are one minute apart unless grouped by timestamp.
        private static List<PullPage> Pages(string history, Func<int, int> sameTime = null, int perPage = 5)
        {
            var rows = new List<PullRow>();
            for (int i = 0; i < history.Length; i++)
            {
                PullRank rank = history[i] == 'T' ? PullRank.Top : history[i] == 'N' ? PullRank.Next : PullRank.Other;
                int minute = sameTime == null ? i : sameTime(i);
                rows.Add(new PullRow(Newest.AddMinutes(-minute), rank, new[] { (byte)(i * 7 % 251), (byte)(i * 13 % 241) }));
            }
            var pages = new List<PullPage>();
            for (int at = 0, number = 1; at < rows.Count || number == 1; at += perPage, number++)
                pages.Add(new PullPage(number, rows.Skip(at).Take(perPage).ToArray()));
            return pages;
        }

        private static PullVerdict See(PullChain chain, IEnumerable<PullPage> pages)
        {
            PullVerdict last = null;
            foreach (PullPage page in pages) last = chain.Observe(page);
            return last;
        }

        [TestMethod]
        public void ACompleteChain_CountsTheRowsBeforeTheTopRow()
        {
            var chain = new PullChain(Rules);
            // 3 + 5 + 4 rows, a second-rank row often enough, then the top row on page 3.
            PullVerdict v = See(chain, Pages("ooNooooNoooNT" + "oo"));
            Assert.AreEqual(PullVerdictKind.Complete, v.Kind);
            Assert.AreEqual(12, v.Count);
            Assert.AreEqual(3, v.Page);
            Assert.AreEqual(3, v.PagesRead);
        }

        [TestMethod]
        public void NoTopRowYet_IsAtLeast_AndNamesThePageToFlipTo()
        {
            var chain = new PullChain(Rules);
            PullVerdict v = See(chain, Pages("ooNooooNoo"));
            Assert.AreEqual(PullVerdictKind.AtLeast, v.Kind);
            Assert.AreEqual(10, v.Count);
            Assert.AreEqual(3, v.Page);
        }

        [TestMethod]
        public void PageOneNotSeen_GivesNothing()
        {
            var chain = new PullChain(Rules);
            PullVerdict v = chain.Observe(Pages("ooNooooNoT")[1]);
            Assert.AreEqual(PullVerdictKind.Nothing, v.Kind);
            Assert.AreEqual(PullGap.FirstPageNotSeen, v.Why);
            Assert.AreEqual(1, v.Page);
        }

        [TestMethod]
        public void ASkippedPage_GivesNothing_UntilItIsRead()
        {
            var chain = new PullChain(Rules);
            List<PullPage> pages = Pages("ooNooooNooooNoT");
            chain.Observe(pages[0]);
            PullVerdict v = chain.Observe(pages[2]);
            Assert.AreEqual(PullVerdictKind.Nothing, v.Kind);
            Assert.AreEqual(PullGap.PageMissing, v.Why);
            Assert.AreEqual(2, v.Page);

            v = chain.Observe(pages[1]);
            Assert.AreEqual(PullVerdictKind.Complete, v.Kind);
            Assert.AreEqual(14, v.Count);
        }

        [TestMethod]
        public void ARefusedPage_IsNamed_AndAnEarlierGoodReadOfItStands()
        {
            var chain = new PullChain(Rules);
            List<PullPage> pages = Pages("ooNooooNoT");
            chain.Observe(pages[0]);
            PullVerdict v = chain.NotRead(2);
            Assert.AreEqual(PullVerdictKind.Nothing, v.Kind);
            Assert.AreEqual(PullGap.PageNotRead, v.Why);
            Assert.AreEqual(2, v.Page);

            Assert.AreEqual(PullVerdictKind.Complete, chain.Observe(pages[1]).Kind);
            // A new pull shifts every page. Discard earlier reads if the current page can no longer be verified.
            v = chain.NotRead(2);
            Assert.AreEqual(PullVerdictKind.Nothing, v.Kind);
            Assert.AreEqual(PullGap.PageNotRead, v.Why);
            Assert.AreEqual(0, chain.PagesHeld);
            Assert.AreEqual(PullGap.FirstPageNotSeen, chain.Observe(pages[1]).Why);
        }

        [TestMethod]
        public void TheTopRowsOwnPull_MustBeWhole()
        {
            // Two simultaneous rows followed by an older row would imply an impossible two-pull.
            var chain = new PullChain(Rules);
            PullVerdict v = See(chain, Pages("oToNo", i => i < 2 ? 0 : i));
            Assert.AreEqual(PullVerdictKind.Nothing, v.Kind);
            Assert.AreEqual(PullGap.GroupSize, v.Why);

            // A ten-pull can span pages. Its highest-rarity row counts even before the group closes.
            chain = new PullChain(Rules);
            List<PullPage> pages = Pages("oToNooooooo" + "N", i => i < 10 ? 0 : i);
            Assert.AreEqual(PullVerdictKind.Complete, chain.Observe(pages[0]).Kind);
            v = chain.Observe(pages[1]);
            Assert.AreEqual(PullVerdictKind.Complete, v.Kind);
            Assert.AreEqual(1, v.Count);

            chain = new PullChain(Rules);
            v = See(chain, Pages("oNooooo", i => i < 4 ? i : 9));
            Assert.AreEqual(PullGap.GroupSize, v.Why);
        }

        [TestMethod]
        public void TheGamesOwnPageCount_SaysWhereTheHistoryEnds()
        {
            PullPage Of(PullPage page, int total) => page with { Total = total };
            List<PullPage> pages = Pages("ooNooooNoo");
            // A full page that is the last by the game's count: the end, nothing to flip to.
            var chain = new PullChain(Rules);
            chain.Observe(Of(pages[0], 2));
            PullVerdict v = chain.Observe(Of(pages[1], 2));
            Assert.AreEqual(PullVerdictKind.AtLeastEnd, v.Kind);
            Assert.AreEqual(10, v.Count);

            // A short page that is not the last: a list still being drawn, never the end.
            chain = new PullChain(Rules);
            v = chain.Observe(Of(new PullPage(1, pages[0].Rows.Take(3).ToArray()), 3));
            Assert.AreEqual(PullVerdictKind.Nothing, v.Kind);
            Assert.AreEqual(PullGap.ShortPage, v.Why);

            chain = new PullChain(Rules);
            chain.Observe(Of(pages[0], 2));
            Assert.AreEqual(PullGap.FirstPageNotSeen, chain.Observe(Of(pages[1], 3)).Why);
        }

        [TestMethod]
        public void ATenPullAcrossTwoPages_Counts()
        {
            var chain = new PullChain(Rules);
            // Two single pulls, then ten rows of one moment over pages 1 to 3, then the top row.
            PullVerdict v = See(chain, Pages("oo" + "oooNoooooo" + "T", i => i < 2 ? i : i < 12 ? 5 : 20));
            Assert.AreEqual(PullVerdictKind.Complete, v.Kind);
            Assert.AreEqual(12, v.Count);
        }

        [TestMethod]
        public void TheSamePageSeenTwice_ChangesNothing()
        {
            var chain = new PullChain(Rules);
            List<PullPage> pages = Pages("ooNooooNoT");
            chain.Observe(pages[0]);
            chain.Observe(pages[1]);
            chain.Observe(pages[0]);
            PullVerdict v = chain.Observe(pages[1]);
            Assert.AreEqual(PullVerdictKind.Complete, v.Kind);
            Assert.AreEqual(9, v.Count);
        }

        [TestMethod]
        public void ASignatureWithinTheTolerance_IsTheSameRow_AndOneOutsideItMeansTheHistoryMoved()
        {
            var chain = new PullChain(Rules);
            List<PullPage> pages = Pages("ooNooooNoT");
            chain.Observe(pages[0]);
            chain.Observe(pages[1]);

            PullPage noisy = new PullPage(2, pages[1].Rows.Select(r => r with { Signature = r.Signature.Select(b => (byte)(b + 3)).ToArray() }).ToArray());
            Assert.AreEqual(PullVerdictKind.Complete, chain.Observe(noisy).Kind);

            // Page 2 now holds other items: a pull was added, every page read before is stale.
            PullPage moved = new PullPage(2, pages[1].Rows.Select(r => r with { Signature = new byte[] { 200, 3 } }).ToArray());
            PullVerdict v = chain.Observe(moved);
            Assert.AreEqual(PullVerdictKind.Nothing, v.Kind);
            Assert.AreEqual(PullGap.FirstPageNotSeen, v.Why);
        }

        [TestMethod]
        public void TimesThatRiseGoingBack_GiveNothing()
        {
            var chain = new PullChain(Rules);
            PullVerdict v = See(chain, Pages("ooNooooNoT", i => i == 6 ? 2 : i));
            Assert.AreEqual(PullVerdictKind.Nothing, v.Kind);
            Assert.AreEqual(PullGap.TimesRise, v.Why);
            Assert.AreEqual(2, v.Page);
        }

        [TestMethod]
        public void ATopRowReadAsALowerOne_IsCaughtByTheRunCap()
        {
            // A run without the highest rarity can reach 89 rows. A 90th implies a missed top row.
            string run = string.Concat(Enumerable.Repeat("oooooooooN", 9));
            var chain = new PullChain(Rules);
            PullVerdict v = See(chain, Pages(run.Substring(0, 89)));
            // 89 rows end on a short page, so this is also the end of the history.
            Assert.AreEqual(PullVerdictKind.AtLeastEnd, v.Kind);
            Assert.AreEqual(89, v.Count);

            chain = new PullChain(Rules);
            v = See(chain, Pages(run));
            Assert.AreEqual(PullVerdictKind.Nothing, v.Kind);
            Assert.AreEqual(PullGap.OverTopRun, v.Why);
        }

        [TestMethod]
        public void TenRowsWithoutASecondRankRow_GiveNothing()
        {
            var chain = new PullChain(Rules);
            Assert.AreEqual(PullVerdictKind.AtLeast, See(chain, Pages("oooooooooN")).Kind);

            chain = new PullChain(Rules);
            PullVerdict v = See(chain, Pages("ooooooooooN"));
            Assert.AreEqual(PullVerdictKind.Nothing, v.Kind);
            Assert.AreEqual(PullGap.OverNextRun, v.Why);
            Assert.AreEqual(2, v.Page);
        }

        [TestMethod]
        public void RowsOfOneMoment_ComeInTheDeclaredGroupSizes()
        {
            // Seven rows are impossible only once the next timestamp closes the group.
            var chain = new PullChain(Rules);
            PullVerdict v = See(chain, Pages("oooNooo" + "oT", i => i < 7 ? 0 : i));
            Assert.AreEqual(PullVerdictKind.Nothing, v.Kind);
            Assert.AreEqual(PullGap.GroupSize, v.Why);

            // Eleven same-time rows are impossible even before the group closes.
            chain = new PullChain(Rules);
            v = See(chain, Pages("oooNooooooo", _ => 0));
            Assert.AreEqual(PullGap.GroupSize, v.Why);

            // A group still open where the reading stops is not judged yet.
            chain = new PullChain(Rules);
            Assert.AreEqual(PullVerdictKind.AtLeast, See(chain, Pages("oooNo", _ => 0)).Kind);
        }

        [TestMethod]
        public void AShortLastPage_IsTheEndOfTheHistory()
        {
            var chain = new PullChain(Rules);
            PullVerdict v = See(chain, Pages("ooNoooo"));
            Assert.AreEqual(PullVerdictKind.AtLeastEnd, v.Kind);
            Assert.AreEqual(7, v.Count);

            chain = new PullChain(Rules);
            v = chain.Observe(new PullPage(1, Array.Empty<PullRow>()));
            Assert.AreEqual(PullVerdictKind.AtLeastEnd, v.Kind);
            Assert.AreEqual(0, v.Count);
        }

        [TestMethod]
        public void RowsAfterAShortPage_GiveNothing()
        {
            var chain = new PullChain(Rules);
            List<PullPage> pages = Pages("ooNooooNoooo");
            chain.Observe(pages[0]);
            chain.Observe(new PullPage(2, pages[1].Rows.Take(3).ToArray()));
            PullVerdict v = chain.Observe(pages[2]);
            Assert.AreEqual(PullVerdictKind.Nothing, v.Kind);
            Assert.AreEqual(PullGap.RowsAfterTheEnd, v.Why);
        }

        [TestMethod]
        public void Reset_ForgetsEverything()
        {
            var chain = new PullChain(Rules);
            See(chain, Pages("ooNoT"));
            chain.Reset();
            Assert.AreEqual(0, chain.PagesHeld);
            Assert.AreEqual(PullGap.FirstPageNotSeen, chain.Evaluate().Why);
        }
    }
}
