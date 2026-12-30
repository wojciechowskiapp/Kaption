using System;
using System.Collections.Generic;

namespace GI_Subtitles.Services.Assist.Table
{
    public enum PullRank
    {
        Other,
        /// <summary>The second rank: the one a game promises every so many pulls.</summary>
        Next,
        /// <summary>The top rank: the row the count stops at.</summary>
        Top,
    }

    // Use game time and rank. Compare ink grids without reading names as text.
    public readonly record struct PullRow(DateTime Time, PullRank Rank, byte[] Signature);

    // Pages use game numbering, newest rows first. With no printed total, a short page marks the end.
    public sealed record PullPage(int Number, PullRow[] Rows, int Total = 0);

    // A guaranteed rank cannot be absent for a full run of the cap. Zero disables that check.
    public sealed record PullRules(int PerPage, int TopRunMax, int NextRunMax, int[] GroupSizes, int SignatureTolerance);

    public enum PullVerdictKind
    {
        Nothing,
        /// <summary>Every page from the first to here is read and none holds a top row yet.</summary>
        AtLeast,
        /// <summary>The same, and the game shows no older pulls.</summary>
        AtLeastEnd,
        Complete,
    }

    public enum PullGap
    {
        None,
        FirstPageNotSeen,
        PageMissing,
        PageNotRead,
        PageNumberNotRead,
        TimesRise,
        GroupSize,
        OverTopRun,
        OverNextRun,
        RowsAfterTheEnd,
        // Only the final page may have fewer rows than expected.
        ShortPage,
    }

    public sealed record PullVerdict(PullVerdictKind Kind, int Count, int Page, PullGap Why, int PagesRead) : AssistDetail;

    // Count back to the latest top rank only across consecutive verified pages.
    // A changed page invalidates the entire history because a new pull can shift every row.
    public sealed class PullChain
    {
        private readonly PullRules _rules;
        private readonly Dictionary<int, PullPage> _pages = new Dictionary<int, PullPage>();
        private readonly int _largestGroup;
        private int _furthest;

        public PullChain(PullRules rules)
        {
            _rules = rules ?? throw new ArgumentNullException(nameof(rules));
            if (rules.PerPage <= 0) throw new ArgumentOutOfRangeException(nameof(rules), "A page holds at least one row.");
            foreach (int size in rules.GroupSizes ?? Array.Empty<int>()) _largestGroup = Math.Max(_largestGroup, size);
        }

        public int PagesHeld => _pages.Count;

        public void Reset()
        {
            _pages.Clear();
            _furthest = 0;
        }

        public PullVerdict Observe(PullPage page)
        {
            if (page == null) throw new ArgumentNullException(nameof(page));
            if (page.Number < 1 || page.Rows == null || page.Rows.Length > _rules.PerPage)
                throw new ArgumentException("A page has a number from 1 and no more rows than a page holds.", nameof(page));
            if (page.Total > 0 && page.Number > page.Total) throw new ArgumentException("A page is not past the last one.", nameof(page));
            if (_pages.TryGetValue(page.Number, out PullPage held) && !Same(held, page)) Reset();
            // Another number of pages than the pages held were read under: the history grew or it is another list.
            foreach (PullPage other in _pages.Values)
            {
                if (other.Total != page.Total)
                {
                    Reset();
                    break;
                }
            }
            _pages[page.Number] = page;
            _furthest = Math.Max(_furthest, page.Number);
            return Evaluate();
        }

        // A failed reread also invalidates a cached page and the count based on it.
        public PullVerdict NotRead(int number)
        {
            if (_pages.ContainsKey(number)) Reset();
            return new PullVerdict(PullVerdictKind.Nothing, 0, number, PullGap.PageNotRead, Contiguous());
        }

        public PullVerdict Evaluate()
        {
            if (!_pages.ContainsKey(1)) return Nothing(PullGap.FirstPageNotSeen, 1, 0);
            int count = 0, withoutNext = 0, group = 0;
            DateTime before = default;
            bool any = false, ended = false;
            PullVerdict complete = null;
            for (int number = 1; ; number++)
            {
                if (!_pages.TryGetValue(number, out PullPage page))
                {
                    // A pull can span the next unread page.
                    if (complete != null) return complete;
                    // At the end of history the final pull must have an allowed size.
                    if (ended && group > 0 && !GroupAllowed(group)) return Nothing(PullGap.GroupSize, number - 1, number - 1);
                    if (number <= _furthest) return Nothing(PullGap.PageMissing, number, number - 1);
                    return new PullVerdict(ended ? PullVerdictKind.AtLeastEnd : PullVerdictKind.AtLeast, count, ended ? number - 1 : number, PullGap.None, number - 1);
                }
                if (ended && page.Rows.Length > 0) return Nothing(PullGap.RowsAfterTheEnd, number, number - 1);
                foreach (PullRow row in page.Rows)
                {
                    if (any && row.Time > before) return Nothing(PullGap.TimesRise, number, number - 1);
                    // Past the top row only its own moment is still looked at: the count is made, the pull must be whole.
                    if (complete != null && row.Time != before) return GroupAllowed(group) ? complete : Nothing(PullGap.GroupSize, number, number - 1);
                    if (any && row.Time == before)
                    {
                        group++;
                    }
                    else
                    {
                        // Rows sharing a timestamp form one pull of a permitted size.
                        if (group > 0 && !GroupAllowed(group)) return Nothing(PullGap.GroupSize, number, number - 1);
                        group = 1;
                    }
                    if (_largestGroup > 0 && group > _largestGroup) return Nothing(PullGap.GroupSize, number, number - 1);
                    before = row.Time;
                    any = true;

                    if (complete != null) continue;
                    if (row.Rank == PullRank.Top)
                    {
                        complete = new PullVerdict(PullVerdictKind.Complete, count, number, PullGap.None, number);
                        continue;
                    }
                    count++;
                    if (_rules.TopRunMax > 0 && count >= _rules.TopRunMax) return Nothing(PullGap.OverTopRun, number, number - 1);
                    if (row.Rank == PullRank.Next) withoutNext = 0;
                    else if (_rules.NextRunMax > 0 && ++withoutNext >= _rules.NextRunMax) return Nothing(PullGap.OverNextRun, number, number - 1);
                }
                bool isShort = page.Rows.Length < _rules.PerPage;
                // With a printed total, a short intermediate page is still loading.
                if (page.Total > 0 && isShort && number < page.Total) return Nothing(PullGap.ShortPage, number, number - 1);
                if (page.Total > 0 ? number == page.Total : isShort) ended = true;
            }
        }

        private static PullVerdict Nothing(PullGap why, int page, int pagesRead) => new PullVerdict(PullVerdictKind.Nothing, 0, page, why, pagesRead);

        private int Contiguous()
        {
            int n = 0;
            while (_pages.ContainsKey(n + 1)) n++;
            return n;
        }

        private bool GroupAllowed(int size)
        {
            if (_rules.GroupSizes == null || _rules.GroupSizes.Length == 0) return true;
            return Array.IndexOf(_rules.GroupSizes, size) >= 0;
        }

        private bool Same(PullPage a, PullPage b)
        {
            if (a.Rows.Length != b.Rows.Length) return false;
            for (int i = 0; i < a.Rows.Length; i++)
            {
                if (a.Rows[i].Time != b.Rows[i].Time || a.Rows[i].Rank != b.Rows[i].Rank) return false;
                if (SignatureDistance(a.Rows[i].Signature, b.Rows[i].Signature) > _rules.SignatureTolerance) return false;
            }
            return true;
        }

        // Scale differences to 0–255 by the fuller grid's ink so name length does not bias the score.
        // Different grid sizes always count as maximally different.
        public static int SignatureDistance(byte[] a, byte[] b)
        {
            if (a == null || b == null) return a == b ? 0 : 255;
            if (a.Length != b.Length) return 255;
            long differs = 0, inkA = 0, inkB = 0;
            for (int i = 0; i < a.Length; i++)
            {
                differs += Math.Abs(a[i] - b[i]);
                inkA += a[i];
                inkB += b[i];
            }
            long ink = Math.Max(inkA, inkB);
            return ink == 0 ? 0 : (int)Math.Min(255, differs * 255 / ink);
        }
    }
}
