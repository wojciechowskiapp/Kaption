using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using GI_Subtitles.Services.Assist;
using GI_Subtitles.Services.Assist.Table;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Games;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;
using PaddleOCRSharp;
using Size = System.Drawing.Size;

namespace GI_Test
{
    /// <summary>
    /// SYNTHETIC pull history pages, drawn here. The layout, colours and font are made up for the fixture manifest
    /// (GI-Test/Fixtures/games/table-reader.json); only the item names are a real game's (Fixtures/assist-table/
    /// synthetic-names.json). A reader that passes on these has working plumbing. It says nothing about how well any
    /// game's real screen is read: real captures replace these before phase 2.
    /// </summary>
    internal sealed class SyntheticHistory
    {
        public sealed record Row(string Name, string Rank, DateTime Time)
        {
            /// <summary>Another ink than the rank's own (a colour no rank has, a top row painted as a lower one).</summary>
            public Color? Ink { get; init; }
            /// <summary>Drawn on two lines, as a long name is in some languages.</summary>
            public bool Wrap { get; init; }
        }

        public sealed class Shot
        {
            /// <summary>The whole list this many canvas pixels lower than the manifest says.</summary>
            public int ShiftY;
            /// <summary>A second page drawn through this one, both half there: a flip caught mid-fade.</summary>
            public int FadeWith;
            public string Filter = "Character Event";
            public bool NoPageNumber;
            /// <summary>From 1: this row's name is drawn half in its own ink and half in the top rank's.</summary>
            public int TwoInks;
        }

        public static readonly Color Paper = Color.FromArgb(240, 233, 228), Dark = Color.FromArgb(70, 70, 74);
        public static readonly Dictionary<string, Color> RankInk = new Dictionary<string, Color>
        {
            ["5"] = Color.FromArgb(193, 120, 20), ["4"] = Color.FromArgb(150, 90, 200), ["3"] = Dark,
        };
        public static readonly DateTime Newest = new DateTime(2026, 11, 28, 21, 4, 37);

        public const int AnchorSide = 48;
        public static readonly byte[] AnchorBlocks = AssistTestKit.Blocks(AnchorSide, AnchorSide, 11);

        public readonly GameManifest Game;
        public readonly GameAssist Assist;
        public readonly GameAssistReader Reader;
        private readonly Dictionary<string, string[]> _names;

        public SyntheticHistory()
        {
            string root = RenderTestKit.RepoRoot();
            Game = GameManifestLoader.Parse(File.ReadAllText(Path.Combine(root, "GI-Test", "Fixtures", "games", "table-reader.json")));
            Assist = Game.Desktop.Assist;
            Reader = Assist.Readers["pulls"];
            using JsonDocument names = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "GI-Test", "Fixtures", "assist-table", "synthetic-names.json")));
            _names = new[] { "5", "4", "3" }.ToDictionary(rank => rank, rank => names.RootElement.GetProperty(rank).EnumerateArray().Select(n => n.GetString()).ToArray());
        }

        public AssistTemplate Template() => AssistTemplate.FromBgr("history-mark", AnchorBlocks, AnchorSide, AnchorSide);

        /// <summary>
        /// A history, newest first: T a top-rank row, N a second-rank one, o any other. Single pulls 97 seconds apart
        /// unless <paramref name="pullOf"/> puts rows into one pull (rows of one pull share its time).
        /// </summary>
        public List<Row> History(string pattern, Func<int, int> pullOf = null)
        {
            var rows = new List<Row>();
            for (int i = 0; i < pattern.Length; i++)
            {
                string rank = pattern[i] == 'T' ? "5" : pattern[i] == 'N' ? "4" : "3";
                string[] pool = _names[rank];
                rows.Add(new Row(pool[(i * 7 + 3) % pool.Length], rank, Newest.AddSeconds(-97 * (pullOf?.Invoke(i) ?? i))));
            }
            return rows;
        }

        public int PagesOf(IReadOnlyList<Row> history) => Math.Max(1, (history.Count + Reader.Table.Rows.PerPage - 1) / Reader.Table.Rows.PerPage);

        public Row[] RowsOf(IReadOnlyList<Row> history, int page) =>
            history.Skip((page - 1) * Reader.Table.Rows.PerPage).Take(Reader.Table.Rows.PerPage).ToArray();

        public Rectangle BoxIn(Rectangle client)
        {
            Assert.IsTrue(AssistGeometry.TryPlace(Reader.Box, Assist.Canvas, client, 0, out Rectangle box), "the box does not fit this window");
            return box;
        }

        /// <summary>Paints the history screen with one page of <paramref name="history"/> on it as the frame the capture holds.</summary>
        public void Draw(MemoryCapture frame, Rectangle client, IReadOnlyList<Row> history, int page, Shot shot = null)
        {
            shot ??= new Shot();
            double scale = AssistGeometry.Scale(Assist.Canvas, client.Size);
            Rectangle box = BoxIn(client);
            box.Offset(-client.Left, -client.Top);
            using var picture = new Bitmap(client.Width, client.Height, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(picture))
            {
                g.Clear(Color.FromArgb(34, 38, 52));
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                using (var paper = new SolidBrush(Paper)) g.FillRectangle(paper, box);
                GameAssistTable t = Reader.Table;
                RectangleF Place(double x, double y, double w, double h) =>
                    new RectangleF((float)(box.Left + x * scale), (float)(box.Top + y * scale), (float)(w * scale), (float)(h * scale));

                int alpha = shot.FadeWith > 0 ? 128 : 255;
                Text(g, shot.Filter, 22 * scale, Color.FromArgb(alpha, Dark), Place(t.Filter.X + 8, t.Filter.Y, t.Filter.W - 8, t.Filter.H), StringAlignment.Near);
                foreach (int shown in shot.FadeWith > 0 ? new[] { page, shot.FadeWith } : new[] { page })
                {
                    Row[] rows = RowsOf(history, shown);
                    for (int i = 0; i < rows.Length; i++)
                    {
                        double top = t.Rows.Y + i * t.Rows.Height + shot.ShiftY;
                        Color ink = Color.FromArgb(alpha, rows[i].Ink ?? RankInk[rows[i].Rank]);
                        string name = rows[i].Wrap ? rows[i].Name + "\n(Refinement Material)" : rows[i].Name;
                        if (shot.TwoInks == i + 1)
                        {
                            int half = name.Length / 2;
                            Text(g, name.Substring(0, half), 24 * scale, ink, Place(t.Name.X + 8, top, 200, t.Rows.Height), StringAlignment.Near);
                            Text(g, name.Substring(half), 24 * scale, RankInk["5"], Place(t.Name.X + 220, top, 400, t.Rows.Height), StringAlignment.Near);
                        }
                        else Text(g, name, 24 * scale, ink, Place(t.Name.X + 8, top, t.Name.W - 8, t.Rows.Height), StringAlignment.Near);
                        Text(g, rows[i].Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), 22 * scale, Color.FromArgb(alpha, Dark),
                            Place(t.Time.X + 8, top, t.Time.W - 8, t.Rows.Height), StringAlignment.Near);
                    }
                }
                if (!shot.NoPageNumber)
                    Text(g, $"{page} / {PagesOf(history)}", 26 * scale, Color.FromArgb(alpha, Dark), Place(t.Page.X, t.Page.Y, t.Page.W, t.Page.H), StringAlignment.Center);
            }
            BitmapData bits = picture.LockBits(new Rectangle(0, 0, picture.Width, picture.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < picture.Height; y++)
                    Marshal.Copy(bits.Scan0 + y * bits.Stride, frame.Pixels, ((client.Top + y) * frame.Width + client.Left) * 4, picture.Width * 4);
            }
            finally
            {
                picture.UnlockBits(bits);
            }
            GameAssistAnchor anchor = Assist.Screens[Reader.Screen].Anchors[0];
            Assert.IsTrue(AssistGeometry.TryPlace(anchor, Assist.Canvas, client, 0, out Rectangle at));
            frame.Paint(AnchorBlocks, AnchorSide, AnchorSide, at);
        }

        private static void Text(Graphics g, string text, double pixels, Color ink, RectangleF where, StringAlignment across)
        {
            using var font = new Font("Segoe UI", (float)pixels, FontStyle.Regular, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(ink);
            using var format = new StringFormat { LineAlignment = StringAlignment.Center, Alignment = across, FormatFlags = StringFormatFlags.NoClip };
            g.DrawString(text, font, brush, where, format);
        }
    }

    /// <summary>
    /// The pull history reader on synthetic pages, through the real watch with the real recognizer on the processor.
    /// Plumbing, not accuracy: see <see cref="SyntheticHistory"/>.
    /// </summary>
    [TestClass]
    public class PullHistoryReaderTests
    {
        private static PaddleOCREngine _engine;
        private static SyntheticHistory _syn;
        private static int _lineReads;
        private static long _lineTicks;

        [ClassInitialize]
        public static void Load(TestContext _)
        {
            _engine = StaminaTestKit.ProcessorEngine();
            _syn = new SyntheticHistory();
        }

        [ClassCleanup]
        public static void Unload()
        {
            _engine?.Dispose();
            _engine = null;
        }

        private static bool ReadLine(Mat line, out string text, out float score)
        {
            long started = Stopwatch.GetTimestamp();
            bool free = _engine.TryRecognizeLine(line, out text, out score);
            _lineTicks += Stopwatch.GetTimestamp() - started;
            _lineReads++;
            return free;
        }

        /// <summary>The watch as the app runs it, on a memory frame of exactly the game's client size.</summary>
        private sealed class Rig
        {
            public long Now = 100_000;
            public readonly FakeAssistHost Host = new FakeAssistHost();
            public readonly List<AssistReading> Read = new List<AssistReading>();
            public readonly AssistWatch Watch;
            public readonly Rectangle Client;
            public bool On = true;
            public int TemplatesLoaded, ReadersBuilt;
            /// <summary>Set: looks are kept here instead of running inside the tick, so the tick can be timed alone.</summary>
            public List<IThreadPoolWorkItem> Held;

            public Rig(Size size, AssistLineReader line = null)
            {
                Client = new Rectangle(0, 0, size.Width, size.Height);
                Host.Frame = new MemoryCapture(size.Width, size.Height);
                Host.Frame.Scene(3);
                Host.Client = Client;
                Host.Game = _syn.Game.GameId;
                Host.Line = line ?? ReadLine;
                Watch = new AssistWatch(Host,
                    (game, id, spec) => { ReadersBuilt++; return AssistReaders.Create(game, id, spec); },
                    id => On && id == "pulls", null,
                    name => name == _syn.Game.GameId ? _syn.Game : null, () => new[] { _syn.Game },
                    clock: () => Now, background: work => work(),
                    queue: item => { if (Held != null) Held.Add(item); else item.Execute(); },
                    loadTemplate: (game, name) => { TemplatesLoaded++; return _syn.Template(); });
                Watch.Read += Read.Add;
            }

            public void Run(int ms)
            {
                for (int t = 0; t < ms; t += 100)
                {
                    Now += 100;
                    Watch.OnCaptureTick();
                }
            }

            public void Show(IReadOnlyList<SyntheticHistory.Row> history, int page, SyntheticHistory.Shot shot = null, int holdMs = 1500)
            {
                _syn.Draw(Host.Frame, Client, history, page, shot);
                Run(holdMs);
            }

            public PullVerdict Last => Read.Count == 0 ? null : (PullVerdict)Read[^1].Detail;
        }

        private static readonly Size[] Sizes = { new Size(1920, 1080), new Size(2560, 1440), new Size(1600, 900) };

        [TestMethod]
        public void TheFixture_IsATableReader_ThisBuildCanRun_AndNoListedGameHasOneYet()
        {
            IAssistReader reader = AssistReaders.Create(_syn.Game, "pulls", _syn.Reader);
            Assert.IsInstanceOfType(reader, typeof(PullHistoryReader));
            Assert.AreEqual("pull-history", reader.Screen);
            Assert.AreEqual(400, reader.PeriodMs);
            Assert.IsTrue(_syn.Reader.Experimental);

            // Phase 2 changes this, with a measured block and real captures in the corpus. Until then no player can
            // meet the reader, whatever is in their Config.
            foreach (GameManifest game in GameRegistry.Current.Listed)
            {
                foreach (var entry in game.Desktop?.Assist?.Readers ?? new Dictionary<string, GameAssistReader>())
                    Assert.AreNotEqual(GameAssistReader.KindTable, entry.Value.Kind, $"{game.Id}/{entry.Key}");
            }
        }

        [TestMethod]
        public void ThroughTheWatch_AHistoryIsCounted_AtThreeWindowSizes()
        {
            // Two single pulls, a ten-pull over pages 1 to 3, then the top row: 12 pulls since it.
            List<SyntheticHistory.Row> history = _syn.History("oo" + "oooNoooooo" + "T" + "oo", i => i < 2 ? i : i < 12 ? 2 : i);
            foreach (Size size in Sizes)
            {
                var rig = new Rig(size);
                rig.Show(history, 1, holdMs: 3500);
                Assert.IsNotNull(rig.Last, $"{size}: page 1 gave no reading");
                Assert.AreEqual(PullVerdictKind.AtLeast, rig.Last.Kind, $"{size}");
                Assert.AreEqual(5, rig.Last.Count);
                Assert.AreEqual(2, rig.Last.Page);

                rig.Show(history, 2);
                Assert.AreEqual(PullVerdictKind.AtLeast, rig.Last.Kind, $"{size}");
                Assert.AreEqual(10, rig.Last.Count);

                rig.Show(history, 3);
                Assert.AreEqual(PullVerdictKind.Complete, rig.Last.Kind, $"{size}: {rig.Last}");
                Assert.AreEqual(12, rig.Last.Count);
                Assert.AreEqual(3, rig.Last.PagesRead);
                // A verdict is said once, not once a look.
                Assert.AreEqual(3, rig.Read.Count, $"{size}");
                Assert.AreEqual("Complete", rig.Read[^1].Text);
                Assert.AreEqual(12, rig.Read[^1].Value);

                // Flipping back changes nothing that is said.
                rig.Show(history, 2);
                rig.Show(history, 1);
                Assert.AreEqual(3, rig.Read.Count, $"{size}");
            }
        }

        [TestMethod]
        public void ASkippedPage_GivesNoNumber_UntilThePlayerFlipsBack()
        {
            List<SyntheticHistory.Row> history = _syn.History("ooNooooNooooNoT");
            var rig = new Rig(Sizes[0]);
            rig.Show(history, 1, holdMs: 3500);
            rig.Show(history, 3);
            Assert.AreEqual(PullVerdictKind.Nothing, rig.Last.Kind);
            Assert.AreEqual(PullGap.PageMissing, rig.Last.Why);
            Assert.AreEqual(2, rig.Last.Page);

            rig.Show(history, 2);
            Assert.AreEqual(PullVerdictKind.Complete, rig.Last.Kind);
            Assert.AreEqual(14, rig.Last.Count);
        }

        [TestMethod]
        public void APageShownForOneLook_IsNotRead()
        {
            List<SyntheticHistory.Row> history = _syn.History("ooNooooNooooNoT");
            var rig = new Rig(Sizes[0]);
            rig.Show(history, 1, holdMs: 3500);
            int said = rig.Read.Count;
            // Page 2 is on screen for 300 ms: one look at most, and a page is read on the second look that matches.
            rig.Show(history, 2, holdMs: 300);
            rig.Show(history, 3);
            Assert.AreEqual(PullGap.PageMissing, rig.Last.Why, "a page seen in passing must count as not read");
            Assert.AreEqual(said + 1, rig.Read.Count);
        }

        [TestMethod]
        public void PagesBuiltToBeRefused_GiveNoNumber()
        {
            List<SyntheticHistory.Row> good = _syn.History("ooNooooNoT");
            var cases = new (string Name, Func<List<SyntheticHistory.Row>> History, SyntheticHistory.Shot Shot)[]
            {
                ("a colour no rank has", () => Change(good, 1, r => r with { Ink = Color.FromArgb(140, 125, 100) }), null),
                ("a name in two colours", () => good, new SyntheticHistory.Shot { TwoInks = 2 }),
                ("the list shifted by half a row", () => good, new SyntheticHistory.Shot { ShiftY = 45 }),
                ("a name on two lines", () => Change(good, 3, r => r with { Wrap = true }), null),
                ("two pages caught mid-fade", () => good, new SyntheticHistory.Shot { FadeWith = 2 }),
                ("no page number", () => good, new SyntheticHistory.Shot { NoPageNumber = true }),
            };
            foreach (var c in cases)
            {
                var rig = new Rig(Sizes[0]);
                rig.Show(c.History(), 1, c.Shot, holdMs: 3500);
                Assert.IsNotNull(rig.Last, $"{c.Name}: the reader said nothing at all; a refusal is a verdict the player is told");
                Assert.AreEqual(PullVerdictKind.Nothing, rig.Last.Kind, $"{c.Name}: {rig.Last}");
                Assert.AreEqual(0, rig.Last.Count, c.Name);
                // And nothing with a number was said on the way there.
                Assert.IsTrue(rig.Read.All(r => ((PullVerdict)r.Detail).Kind == PullVerdictKind.Nothing), c.Name);
            }
        }

        private static List<SyntheticHistory.Row> Change(List<SyntheticHistory.Row> history, int index, Func<SyntheticHistory.Row, SyntheticHistory.Row> how)
        {
            var changed = new List<SyntheticHistory.Row>(history);
            changed[index] = how(changed[index]);
            return changed;
        }

        [TestMethod]
        public void ATopRowPaintedAsALowerOne_IsCaughtByTheRunCap()
        {
            // The dangerous misread: the only top row among 95 looks like a second-rank row. The reader cannot see
            // that; the count would run to 95, and no real history holds 90 rows without a top row.
            string pattern = string.Concat(Enumerable.Repeat("ooooooooN", 7)) + "T" + string.Concat(Enumerable.Repeat("ooooooooN", 4));
            List<SyntheticHistory.Row> history = _syn.History(pattern);
            int top = pattern.IndexOf('T');
            history = Change(history, top, r => r with { Ink = SyntheticHistory.RankInk["4"] });
            var rig = new Rig(Sizes[0]);
            int pages = _syn.PagesOf(history);
            for (int page = 1; page <= pages; page++) rig.Show(history, page, holdMs: page == 1 ? 3500 : 1300);
            Assert.AreEqual(PullVerdictKind.Nothing, rig.Last.Kind, rig.Last.ToString());
            Assert.AreEqual(PullGap.OverTopRun, rig.Last.Why);
            Assert.IsTrue(rig.Read.All(r => r.Value < 90), "no count at or above the cap was ever said");
        }

        [TestMethod]
        public void AnotherFilter_ADifferentWindowSize_AndAClosedScreen_DropThePagesRead()
        {
            List<SyntheticHistory.Row> history = _syn.History("ooNooooNooooNoT");
            var rig = new Rig(Sizes[0]);
            rig.Show(history, 1, holdMs: 3500);
            rig.Show(history, 2);
            Assert.AreEqual(10, rig.Last.Count);

            // The player picks another list: page 2 of it proves nothing without its own page 1.
            rig.Show(history, 2, new SyntheticHistory.Shot { Filter = "Weapon Event" });
            Assert.AreEqual(PullVerdictKind.Nothing, rig.Last.Kind);
            Assert.AreEqual(PullGap.FirstPageNotSeen, rig.Last.Why);

            // The reader itself, look by look: the watch's clock is the test's, the reader's gap is the picture's own time.
            using IAssistReader reader = AssistReaders.Create(_syn.Game, "pulls", _syn.Reader);
            Rectangle box = _syn.BoxIn(rig.Client);
            DateTimeOffset at = DateTimeOffset.UtcNow;
            AssistReading Look(int page, Size client, ref DateTimeOffset when, int looks = 3)
            {
                _syn.Draw(rig.Host.Frame, rig.Client, history, page);
                AssistReading said = default;
                for (int i = 0; i < looks; i++)
                {
                    when += TimeSpan.FromMilliseconds(400);
                    AssistReading reading = LookAt(reader, rig.Host.Frame, box, client, when);
                    if (reading.Outcome == AssistOutcome.Read) said = reading;
                }
                return said;
            }
            AssistReading first = Look(1, rig.Client.Size, ref at);
            Assert.AreEqual(5, first.Value, $"{first.Outcome} {first.Detail}");
            Assert.AreEqual(10, Look(2, rig.Client.Size, ref at).Value);

            // Closed for five seconds and opened again on page 3: the earlier pages are gone.
            at += TimeSpan.FromSeconds(5);
            var after = (PullVerdict)Look(3, rig.Client.Size, ref at).Detail;
            Assert.AreEqual(PullGap.FirstPageNotSeen, after.Why);

            // Flipping back fills the chain again, from this opening's own pages only.
            Assert.AreEqual(PullGap.PageMissing, ((PullVerdict)Look(1, rig.Client.Size, ref at).Detail).Why);
            Assert.AreEqual(14, Look(2, rig.Client.Size, ref at).Value);
            // The window changed size between two looks: places moved, the pages read before are not trusted.
            var resized = (PullVerdict)Look(3, new Size(1921, 1080), ref at).Detail;
            Assert.AreEqual(PullGap.FirstPageNotSeen, resized.Why);
        }

        private static unsafe AssistReading LookAt(IAssistReader reader, MemoryCapture frame, Rectangle box, Size client, DateTimeOffset at)
        {
            var copy = new byte[FrameRegions.BytesFor(box)];
            Assert.AreEqual(FrameCopy.Copied, frame.TryCopyFromLastFrame(new[] { box }, copy));
            fixed (byte* p = copy)
            {
                return reader.Look(new AssistPixels((IntPtr)p, box.Width, box.Height), client, at, ReadLine);
            }
        }

        [TestMethod]
        public void ABusyTextEngine_ReadsNothing_AndThePageIsReadWhenItIsFree()
        {
            List<SyntheticHistory.Row> history = _syn.History("ooNoT");
            bool busy = true;
            int asked = 0;
            var rig = new Rig(Sizes[0], (Mat line, out string text, out float score) =>
            {
                asked++;
                text = null;
                score = 0;
                return !busy && ReadLine(line, out text, out score);
            });
            rig.Show(history, 1, holdMs: 5000);
            Assert.AreEqual(0, rig.Read.Count);
            Assert.IsTrue(asked > 0, "the reader never tried");
            busy = false;
            rig.Run(1500);
            Assert.AreEqual(PullVerdictKind.Complete, rig.Last.Kind);
            Assert.AreEqual(4, rig.Last.Count);
        }

        [TestMethod]
        public void TwoSureReadsThatDisagree_AreNotARead()
        {
            // Every second recognition comes back with another last digit, as sure as the first: one of the two is
            // wrong and nothing says which, so the page is not read.
            List<SyntheticHistory.Row> history = _syn.History("ooNoT");
            int calls = 0;
            var rig = new Rig(Sizes[0], (Mat line, out string text, out float score) =>
            {
                bool free = ReadLine(line, out text, out score);
                if (free && calls++ % 2 == 1 && text.Length > 0)
                    text = text.Substring(0, text.Length - 1) + (text[^1] == '1' ? '2' : '1');
                return free;
            });
            rig.Show(history, 1, holdMs: 5000);
            Assert.IsNotNull(rig.Last);
            Assert.IsTrue(rig.Read.All(r => ((PullVerdict)r.Detail).Kind == PullVerdictKind.Nothing), "a count was said on reads that disagree");
        }

        [TestMethod]
        public void ALongPeriod_StillReads_BecauseTheGapFollowsIt()
        {
            var spec = GameManifestLoader.Parse(File.ReadAllText(Path.Combine(RenderTestKit.RepoRoot(), "GI-Test", "Fixtures", "games", "table-reader.json")));
            GameAssistReader slow = spec.Desktop.Assist.Readers["pulls"];
            slow.Table.PeriodMs = 5000;
            using var reader = (PullHistoryReader)AssistReaders.Create(spec, "pulls", slow);
            Assert.IsTrue(reader.Gap > TimeSpan.FromMilliseconds(reader.PeriodMs * 2), $"gap {reader.Gap}");

            var frame = new MemoryCapture(1920, 1080);
            var client = new Rectangle(0, 0, 1920, 1080);
            _syn.Draw(frame, client, _syn.History("ooNoT"), 1);
            DateTimeOffset at = DateTimeOffset.UtcNow;
            AssistReading said = default;
            for (int i = 0; i < 3; i++)
            {
                at += TimeSpan.FromMilliseconds(5000);
                AssistReading reading = LookAt(reader, frame, _syn.BoxIn(client), client.Size, at);
                if (reading.Outcome == AssistOutcome.Read) said = reading;
            }
            Assert.AreEqual(4, said.Value, "looks five seconds apart are one opening for a reader that looks every five seconds");
        }

        [TestMethod]
        public void AWindowOfAnUnmeasuredShape_AndAScreenThatIsNotTheHistory_AreNeverRead()
        {
            List<SyntheticHistory.Row> history = _syn.History("ooNoT");
            // 21:9 is not in the fixture's checked shapes: no fixed place, so no probe and no table.
            var wide = new Rig(new Size(2560, 1080));
            wide.Run(10_000);
            Assert.AreEqual(0, wide.Host.Frame.Copies);
            Assert.AreEqual(0, wide.Read.Count);

            // The right shape, another menu: the anchor is probed once a second and the table is never copied.
            var rig = new Rig(Sizes[0]);
            rig.Run(10_000);
            Assert.AreEqual(0, rig.Read.Count);
            Assert.IsTrue(rig.Host.Frame.Rectangles <= 11, $"{rig.Host.Frame.Rectangles} rectangles in ten seconds");

            // One of Kaption's own windows over the list: the look is skipped, not read around.
            rig.Host.Own.Add(new Rectangle(600, 500, 400, 80));
            rig.Show(history, 1, holdMs: 5000);
            Assert.AreEqual(0, rig.Read.Count);
        }

        [TestMethod]
        public void SwitchedOff_TheTickCopiesNothing_BuildsNothing_AndAllocatesNothing()
        {
            List<SyntheticHistory.Row> history = _syn.History("ooNoT");
            var rig = new Rig(Sizes[0]) { On = false };
            rig.Watch.SettingsChanged();
            Assert.IsFalse(rig.Watch.IsOn);
            // The history is on screen the whole time: with the switch off that changes nothing.
            _syn.Draw(rig.Host.Frame, rig.Client, history, 1);
            rig.Run(1000);
            long before = GC.GetAllocatedBytesForCurrentThread();
            rig.Run(60_000);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.AreEqual(0, allocated, "bytes allocated by 600 capture ticks with the switch off");
            Assert.AreEqual(0, rig.Host.Frame.Copies);
            Assert.AreEqual(0, rig.ReadersBuilt);
            Assert.AreEqual(0, rig.TemplatesLoaded);
            Assert.AreEqual(0, rig.Read.Count);
        }

        [TestMethod]
        public void TheHelperCard_DoesNotListAnExperiment()
        {
            AssistCardModel card = AssistCardModel.Build(_syn.Game, _ => false, Array.Empty<AssistStoredReading>(), (_, fallback) => fallback, CultureInfo.InvariantCulture);
            Assert.AreEqual(0, card.Readers.Count);
            Assert.IsNotNull(card.NothingToRead);
        }

        [TestMethod]
        public void ReaderCode_NamesNoGame()
        {
            string root = Path.Combine(RenderTestKit.RepoRoot(), "GI-Subtitles", "Services", "Assist");
            var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (GameManifest game in GameRegistry.Current.Listed)
            {
                foreach (string name in new[] { game.Id, game.GameId, game.Name, game.ShortName }.Concat(game.Aliases ?? Array.Empty<string>()).Concat(game.LegacyIds ?? Array.Empty<string>()))
                {
                    if (!string.IsNullOrWhiteSpace(name) && name.Length >= 3) words.Add(name);
                }
            }
            Assert.IsTrue(words.Count >= 10, "the registry gave too few names to look for");
            var found = new List<string>();
            foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                string code = File.ReadAllText(file);
                foreach (string word in words)
                {
                    // Whole words only: "zzz" inside another identifier is not the game.
                    var match = System.Text.RegularExpressions.Regex.Match(code, @"(?<![A-Za-z0-9])" + System.Text.RegularExpressions.Regex.Escape(word) + @"(?![A-Za-z0-9])",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (match.Success) found.Add($"{Path.GetFileName(file)}: \"{match.Value}\"");
                }
            }
            Assert.AreEqual(0, found.Count, "Reader code names a game; its values belong in the game's manifest: " + string.Join(", ", found));
        }

        [TestMethod]
        public void TheTableReader_UsesNoNetwork_NoTimer_NoFile_AndNoInput()
        {
            string root = Path.Combine(RenderTestKit.RepoRoot(), "GI-Subtitles", "Services", "Assist", "Table");
            string[] banned = { "System.Net", "HttpClient", "Timer", "File.", "Directory.", "Config.", "Process", "SendInput", "SendMessage", "PostMessage", "Task.Run", "new Thread" };
            foreach (string file in Directory.EnumerateFiles(root, "*.cs"))
            {
                string code = File.ReadAllText(file);
                foreach (string word in banned)
                    Assert.IsFalse(code.Contains(word, StringComparison.Ordinal), $"{Path.GetFileName(file)} holds \"{word}\": a table reader looks at pixels it is handed and does nothing else.");
            }
        }

        [TestMethod]
        public void TimeAndPageNumber_AreTakenDigitForDigit()
        {
            const string format = "yyyy-MM-ddHH:mm:ss";
            Assert.IsTrue(TableText.TryTime("2026-11-28 21:04:37", format, out DateTime time));
            Assert.AreEqual(new DateTime(2026, 11, 28, 21, 4, 37), time);
            Assert.IsTrue(TableText.TryTime("2026-11-2821:04:37", format, out _), "recognition drops spaces");
            foreach (string wrong in new[] { "2026-11-28 21:04:3", "2026-11-28 2l:04:37", "2026-11-28 21.04.37", "2026-13-28 21:04:37", "2026-02-30 21:04:37", "2026-11-28 24:04:37", "O026-11-28 21:04:37", "", null, "2026-11-28 21:04:377" })
                Assert.IsFalse(TableText.TryTime(wrong, format, out _), wrong);

            Assert.IsTrue(TableText.TryPageNumber("3 / 12", "n/m", out int page, out int total));
            Assert.AreEqual((3, 12), (page, total));
            Assert.IsTrue(TableText.TryPageNumber("7", "n", out page, out total));
            Assert.AreEqual((7, 0), (page, total));
            foreach ((string text, string shape) in new[] { ("3", "n/m"), ("3/12", "n"), ("13/12", "n/m"), ("0/12", "n/m"), ("l/12", "n/m"), ("3/", "n/m"), ("", "n"), ("3 of 12", "n/m") })
                Assert.IsFalse(TableText.TryPageNumber(text, shape, out _, out _), text);
        }

        /// <summary>
        /// The bench: every row of a 60-row synthetic history against what was drawn, at three window sizes, and what
        /// the reader costs. The numbers go to the test output and to %TEMP%\kaption-tests\pull-history-bench.txt.
        /// Limits of the measurement: the frame is memory, not a DXGI texture; recognition runs on the processor;
        /// the pages are synthetic.
        /// </summary>
        [TestMethod]
        public void Bench_SyntheticPages_ZeroWrongRows_AndWhatTheReaderCosts()
        {
            string pattern = string.Concat(Enumerable.Repeat("oooNooooNoooooNooooT", 3));
            List<SyntheticHistory.Row> history = _syn.History(pattern, i => i < 10 ? 0 : i);
            var report = new StringBuilder();
            report.AppendLine("Pull history reader on SYNTHETIC pages (plumbing, not accuracy). " + DateTime.UtcNow.ToString("u", CultureInfo.InvariantCulture));
            double ms = 1000.0 / Stopwatch.Frequency;
            int wrongRows = 0, rowsRead = 0, rowsRefused = 0;

            foreach (Size size in Sizes.Append(new Size(3840, 2160)))
            {
                var client = new Rectangle(0, 0, size.Width, size.Height);
                var frame = new MemoryCapture(size.Width, size.Height);
                Rectangle box = _syn.BoxIn(client);
                var pages = new TablePageReader(_syn.Reader.Box, _syn.Reader.Table);
                var copy = new byte[FrameRegions.BytesFor(box)];
                long copyTicks = 0, printTicks = 0, readTicks = 0;
                int reads0 = _lineReads;
                long line0 = _lineTicks;
                int pageCount = _syn.PagesOf(history);
                for (int page = 1; page <= pageCount; page++)
                {
                    _syn.Draw(frame, client, history, page);
                    long t0 = Stopwatch.GetTimestamp();
                    frame.TryCopyFromLastFrame(new[] { box }, copy);
                    long t1 = Stopwatch.GetTimestamp();
                    TablePage read;
                    unsafe
                    {
                        fixed (byte* p = copy)
                        {
                            var pixels = new AssistPixels((IntPtr)p, box.Width, box.Height);
                            ulong print = pages.Fingerprint(pixels);
                            long t2 = Stopwatch.GetTimestamp();
                            read = pages.Read(pixels, print, ReadLine);
                            readTicks += Stopwatch.GetTimestamp() - t2;
                            printTicks += t2 - t1;
                        }
                    }
                    copyTicks += t1 - t0;
                    SyntheticHistory.Row[] drawn = _syn.RowsOf(history, page);
                    Assert.AreEqual(page, read.Number, $"{size.Width}x{size.Height}: the page number of a clean page");
                    Assert.AreEqual(pageCount, read.Total, $"{size.Width}x{size.Height}: the page count of a clean page");
                    for (int i = 0; i < drawn.Length; i++)
                    {
                        TableRow row = i < read.Rows.Length ? read.Rows[i] : default;
                        if (row.State != TableRowState.Read) rowsRefused++;
                        else
                        {
                            rowsRead++;
                            if (row.Time != drawn[i].Time || row.Rank != drawn[i].Rank) wrongRows++;
                        }
                    }
                }
                int lineReads = _lineReads - reads0;
                report.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"{size.Width}x{size.Height}: box {box.Width}x{box.Height} ({copy.Length / 1048576.0:0.0} MB); copy on the tick {copyTicks * ms / pageCount:0.00} ms; "
                    + $"fingerprint {printTicks * ms / pageCount:0.00} ms; page read {readTicks * ms / pageCount:0} ms of which {lineReads / pageCount} recognitions at {(_lineTicks - line0) * ms / Math.Max(1, lineReads):0.0} ms"));
            }

            // The tick itself, with the look held back so only the tick is timed.
            foreach (Size size in new[] { Sizes[0], new Size(3840, 2160) })
            {
                var off = new Rig(size) { On = false };
                off.Watch.SettingsChanged();
                long started = Stopwatch.GetTimestamp();
                for (int i = 0; i < 1_000_000; i++) off.Watch.OnCaptureTick();
                double offNs = (Stopwatch.GetTimestamp() - started) * ms * 1_000_000 / 1_000_000;

                (double absentMs, int absentCopies) = TickCost(new Rig(size) { Held = new List<IThreadPoolWorkItem>() }, null, ms);
                (double shownMs, int shownCopies) = TickCost(new Rig(size) { Held = new List<IThreadPoolWorkItem>() }, history, ms);
                report.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"{size.Width}x{size.Height} tick: switch off {offNs:0} ns a tick; on, history not open {absentMs:0.000} ms a second ({absentCopies} copies in 10 s); "
                    + $"on, history open {shownMs:0.00} ms a second ({shownCopies} copies in 10 s)"));
            }
            report.AppendLine($"rows read {rowsRead}, refused {rowsRefused}, wrong {wrongRows}");

            string text = report.ToString();
            Console.WriteLine(text);
            string folder = Path.Combine(Path.GetTempPath(), "kaption-tests");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "pull-history-bench.txt"), text);

            Assert.AreEqual(0, wrongRows, text);
            Assert.AreEqual(0, rowsRefused, "a clean synthetic page had a refused row:\n" + text);
            Assert.AreEqual(history.Count * (Sizes.Length + 1), rowsRead);
        }

        /// <summary>Ten simulated seconds; the time the capture ticks themselves took, per second, with each look run after its tick.</summary>
        private static (double MsPerSecond, int Copies) TickCost(Rig rig, List<SyntheticHistory.Row> history, double ms)
        {
            // Every tick holds a new frame, as over a moving game picture: the worst case for copies.
            if (history != null) _syn.Draw(rig.Host.Frame, rig.Client, history, 1);
            for (int warm = 0; warm < 30; warm++) Step(rig, out _);
            int copies = rig.Host.Frame.Copies;
            long spent = 0;
            for (int t = 0; t < 100; t++)
            {
                Step(rig, out long ticks);
                spent += ticks;
            }
            return (spent * ms / 10, rig.Host.Frame.Copies - copies);
        }

        private static void Step(Rig rig, out long ticks)
        {
            rig.Now += 100;
            long started = Stopwatch.GetTimestamp();
            rig.Watch.OnCaptureTick();
            ticks = Stopwatch.GetTimestamp() - started;
            foreach (IThreadPoolWorkItem look in rig.Held) look.Execute();
            rig.Held.Clear();
        }
    }
}
