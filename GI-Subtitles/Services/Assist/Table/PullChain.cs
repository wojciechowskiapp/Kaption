using System;
using System.Collections.Generic;

namespace GI_Subtitles.Services.Assist.Table
{
    /// <summary>What a row of a pull history is worth to the count.</summary>
    public enum PullRank
    {
        Other,
        /// <summary>The second rank: the one a game promises every so many pulls.</summary>
        Next,
        /// <summary>The top rank: the row the count stops at.</summary>
        Top,
    }

    /// <summary>One vouched-for row: the game's own time, its rank and its name's ink as a small grid (never read as text).</summary>
    public readonly record struct PullRow(DateTime Time, PullRank Rank, byte[] Signature);

    /// <summary>
    /// One page as the game numbers it, its filled rows newest first. <see cref="Total"/> is the number of pages the
    /// game prints beside it ("3/12"), 0 when it prints none: then a page with fewer rows than a page holds is the last.
    /// </summary>
    public sealed record PullPage(int Number, PullRow[] Rows, int Total = 0);

    /// <summary>
    /// The numbers a game's manifest gives the count. A cap is the pull on which that rank is certain, so a run of
    /// that many rows without one cannot be real; 0 switches a check off.
    /// </summary>
    public sealed record PullRules(int PerPage, int TopRunMax, int NextRunMax, int[] GroupSizes, int SignatureTolerance);

    public enum PullVerdictKind
    {
        /// <summary>No number: <see cref="PullVerdict.Why"/> and <see cref="PullVerdict.Page"/> say what is missing.</summary>
        Nothing,
        /// <summary>Every page from the first to here is read and none holds a top row yet.</summary>
        AtLeast,
        /// <summary>The same, and the game shows no older pulls.</summary>
        AtLeastEnd,
        /// <summary>Every page from the first to the one with the top row is read and every check holds.</summary>
        Complete,
    }

    /// <summary>Why there is no number. Each is "flip to that page" or "this is not a history I can vouch for".</summary>
    public enum PullGap
    {
        None,
        FirstPageNotSeen,
        /// <summary>A page between the first and the furthest one read was never read.</summary>
        PageMissing,
        /// <summary>The page on screen had a row that was refused.</summary>
        PageNotRead,
        /// <summary>The page number itself was not read.</summary>
        PageNumberNotRead,
        TimesRise,
        GroupSize,
        OverTopRun,
        OverNextRun,
        RowsAfterTheEnd,
        /// <summary>A page that is not the last by the game's own count has fewer rows than a page holds.</summary>
        ShortPage,
    }

    /// <summary>
    /// What the pages read so far prove. <see cref="Page"/> is the page the verdict is about: the one with the top
    /// row, the next one to flip to, or the one that is missing.
    /// </summary>
    public sealed record PullVerdict(PullVerdictKind Kind, int Count, int Page, PullGap Why, int PagesRead) : AssistDetail;

    /// <summary>
    /// Pages of a pull history in, what they prove out. The count is the rows from the newest back to the first
    /// top-rarity row, and it is given only when every page from the first to that row was read, in the game's own
    /// numbering, and nothing about them is impossible. Pure: no pixels, no clock, nothing kept outside this object.
    /// A page that comes back with other rows means the history moved, and everything read before it is dropped.
    /// </summary>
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

        /// <summary>A page whose every row was vouched for.</summary>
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

        /// <summary>
        /// The page on screen was not read (a row was refused). If that page was held, what was held may be an older
        /// state of it (a pull shifts every row), so everything read so far goes: a count never rests on a page that
        /// could not be read again.
        /// </summary>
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
                    // The rows of the top row's moment run on to a page not read yet: so far they are a size the game has.
                    if (complete != null) return complete;
                    // The history ended: its last moment is whole, so it is one pull of a size the game has.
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
                        // The rows of one moment ended: together they were one pull, of a size the game has.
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
                // With the game's own count of pages the last page is the one it says; a short page before it is a
                // list still being drawn. Without the count a short page is the only sign of the end.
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

        /// <summary>
        /// How far two ink grids are apart, 0 (the same) to 255: what differs between them as a share of the ink of
        /// the fuller one, so a short name and a long one are judged alike. Grids of two sizes are as far apart as can be.
        /// </summary>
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
