using System;
using System.Drawing;
using GI_Subtitles.Services.Games;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Assist.Table
{
    /// <summary>
    /// The pull count as a reader of the screen watch: while the player has the game's pull history open, each page
    /// they flip to is read once it stands still, and the pages read so far say how many pulls lie between the
    /// newest row and the last top-rarity one, or what is still missing. Nothing is kept: the pages are forgotten when the screen
    /// closes, when the window changes size and when the list's filter changes, and nothing is written or sent.
    /// Which game it is, where its rows are and what its ranks look like is the manifest's; this class knows no game.
    /// </summary>
    public sealed class PullHistoryReader : IAssistReader
    {
        /// <summary>
        /// Looks further apart than this are two openings of the screen: the pages of the first are dropped. A screen
        /// that closed is not looked at for at least two probes, so the least is above that; a reader with a long
        /// period waits two of its own periods (<see cref="Gap"/>).
        /// </summary>
        public static readonly TimeSpan LeastGap = TimeSpan.FromSeconds(3);
        public const int MinPeriodMs = 200, MaxPeriodMs = 5000, DefaultPeriodMs = 500;
        /// <summary>How far two ink grids may be apart (<see cref="PullChain.SignatureDistance"/>) and still be the same name or the same filter: a tenth of the ink.</summary>
        public const int SignatureTolerance = 25;

        private readonly GameManifest _game;
        private readonly GameAssistReader _spec;
        private readonly GameAssistCanvas _canvas;
        private readonly TablePageReader _pages;
        private readonly PullChain _chain;
        private readonly string _top, _next;

        private Size _client;
        private DateTimeOffset _lastLook;
        private bool _looked;
        private ulong _seen, _done;
        private bool _anySeen, _anyDone;
        private byte[] _filter;
        private PullVerdict _said;

        private PullHistoryReader(GameManifest game, string id, GameAssistReader spec, GameAssistCanvas canvas)
        {
            _game = game;
            Id = id;
            _spec = spec;
            _canvas = canvas;
            _pages = new TablePageReader(spec.Box, spec.Table);
            _top = spec.Pulls.Top;
            _next = spec.Pulls.Next;
            _chain = new PullChain(new PullRules(spec.Table.Rows.PerPage, spec.Pulls.TopRunMax, spec.Pulls.NextRunMax, spec.Pulls.GroupSizes, SignatureTolerance));
            PeriodMs = Math.Clamp(spec.Table.PeriodMs > 0 ? spec.Table.PeriodMs : DefaultPeriodMs, MinPeriodMs, MaxPeriodMs);
            Gap = TimeSpan.FromMilliseconds(Math.Max(LeastGap.TotalMilliseconds, PeriodMs * 2 + 1000));
        }

        /// <summary>The reader for a manifest entry, or null when the entry lacks something it needs (it then stays off).</summary>
        public static PullHistoryReader ForGame(GameManifest game, string id, GameAssistReader spec)
        {
            GameAssistCanvas canvas = game?.Desktop?.Assist?.Canvas;
            if (canvas == null || spec?.Pulls == null || string.IsNullOrEmpty(spec.Screen) || !TablePageReader.Usable(spec.Box, spec.Table)) return null;
            if (string.IsNullOrEmpty(spec.Pulls.Top) || !spec.Table.Ranks.ContainsKey(spec.Pulls.Top)) return null;
            if (!string.IsNullOrEmpty(spec.Pulls.Next) && !spec.Table.Ranks.ContainsKey(spec.Pulls.Next)) return null;
            return new PullHistoryReader(game, id, spec, canvas);
        }

        public string Id { get; }
        public string LogName => "Pull history reader";
        public string Screen => _spec.Screen;
        public int PeriodSeconds => (PeriodMs + 999) / 1000;
        public int PeriodMs { get; }
        /// <summary>How far apart two looks may be and still belong to one opening of the screen.</summary>
        public TimeSpan Gap { get; }
        // A subtitle or a card over the list: the look is skipped, never read around.
        public bool BlacksOutOwnWindows => false;

        public Rectangle Area(Rectangle client, bool fixedPlacesAllowed) =>
            fixedPlacesAllowed && AssistGeometry.TryPlace(_spec.Box, _canvas, client, 0, out Rectangle placed) ? placed : Rectangle.Empty;

        public AssistReading Look(AssistPixels pixels, Size client, DateTimeOffset capturedAt, AssistLineReader read)
        {
            if (_looked && (client != _client || capturedAt - _lastLook > Gap || capturedAt < _lastLook)) Forget();
            _looked = true;
            _client = client;
            _lastLook = capturedAt;

            // A page is read once it was seen twice with the same pixels: a list that is still fading in is not a page.
            ulong print = _pages.Fingerprint(pixels);
            if (!_anySeen || print != _seen)
            {
                _seen = print;
                _anySeen = true;
                return Quiet(AssistOutcome.NotShown, capturedAt);
            }
            if (_anyDone && print == _done) return Quiet(AssistOutcome.NotShown, capturedAt);

            TablePage page = _pages.Read(pixels, print, read);
            if (page.Outcome == AssistOutcome.Busy) return Quiet(AssistOutcome.Busy, capturedAt);
            _done = print;
            _anyDone = true;

            if (page.Filter != null)
            {
                // Another list than the one the pages so far belong to: they prove nothing about this one.
                if (_filter != null && PullChain.SignatureDistance(_filter, page.Filter) > SignatureTolerance) _chain.Reset();
                _filter = page.Filter;
            }

            PullVerdict verdict;
            if (page.Outcome == AssistOutcome.Refused)
            {
                if (Logger.IsDebugEnabled)
                    Logger.Log.Debug($"Pull history: a page was not read ({page.Refusal}, row {page.RefusedRow}).");
                verdict = page.Number > 0
                    ? _chain.NotRead(page.Number)
                    : new PullVerdict(PullVerdictKind.Nothing, 0, 0, PullGap.PageNumberNotRead, 0);
            }
            else
            {
                verdict = _chain.Observe(ToPullPage(page));
            }
            if (verdict == _said) return Quiet(AssistOutcome.NotShown, capturedAt);
            _said = verdict;
            if (Logger.IsDebugEnabled)
                Logger.Log.Debug($"Pull history: {verdict.Kind} ({verdict.Why})."); // never the count or a page: nothing read is kept, a log included
            return new AssistReading(_game.Id, Id, AssistOutcome.Read, AssistRefusal.None, verdict.Count, verdict.Kind.ToString(), capturedAt) { Detail = verdict };
        }

        private PullPage ToPullPage(TablePage page)
        {
            int filled = 0;
            while (filled < page.Rows.Length && page.Rows[filled].State == TableRowState.Read) filled++;
            var rows = new PullRow[filled];
            for (int i = 0; i < filled; i++)
            {
                TableRow row = page.Rows[i];
                PullRank rank = row.Rank == _top ? PullRank.Top : row.Rank == _next ? PullRank.Next : PullRank.Other;
                rows[i] = new PullRow(row.Time, rank, row.Signature);
            }
            return new PullPage(page.Number, rows, page.Total);
        }

        private AssistReading Quiet(AssistOutcome outcome, DateTimeOffset at) => AssistReading.Nothing(_game.Id, Id, outcome, at);

        private void Forget()
        {
            _chain.Reset();
            _anySeen = _anyDone = false;
            _filter = null;
            _said = null;
        }

        public void Dispose()
        {
        }
    }
}
