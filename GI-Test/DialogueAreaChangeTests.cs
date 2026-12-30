using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Automation;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Services.Validation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    [TestClass]
    public class DialogueAreaChangeTests
    {
        private static readonly Rectangle Desktop = new(0, 0, 7680, 4320);

        // WuWa dialogue can overlap the idle panel at the bottom of the screen. Move it whenever the area changes.
        [TestMethod]
        public void APlacedFrame_NeverHasThePanelInsideIt_OnceThePanelFollowsTheFrame()
        {
            double referenceHeight = 0;
            RunSta(() => referenceHeight = SubtitleCard.ReferenceHeight(OverlayStyle.Default) + 10);
            Assert.IsTrue(referenceHeight > 20, "the one-line panel has a height");

            var sizes = new (Rectangle Client, double Scale)[]
            {
                (new Rectangle(0, 0, 1920, 1080), 1.0),
                (new Rectangle(0, 0, 2560, 1440), 1.25),
                (new Rectangle(0, 0, 3840, 2160), 1.5),
            };
            int checkedFrames = 0;
            foreach (GameRegionProfile profile in GameRegistry.Current.Profiles)
            {
                if (profile.DialogueText == null) continue;
                foreach (var (client, scale) in sizes)
                {
                    var placed = DialogueAreaPlacement.Place(profile, client, Desktop);
                    Assert.AreEqual(PlacementStatus.Placed, placed.Status, $"{profile.GameId} {client.Size}");
                    Rectangle area = placed.Area;
                    var frame = new System.Windows.Rect(area.X, area.Y, area.Width, area.Height);
                    // Model both the idle strip and a single line with a speaker name.
                    foreach (double height in new[] { 20.0, referenceHeight })
                    {
                        double top = OverlayPlacement.WindowTop(area.Y / scale, profile.SubtitlePadVertical, referenceHeight, height);
                        var panel = new System.Windows.Rect(client.X, top * scale, client.Width, height * scale);
                        var check = OverlayRegionValidator.Check(panel, frame, System.Windows.Rect.Empty, overlayIsProjected: false);
                        Assert.IsFalse(check.HasOverlap, $"{profile.GameId} at {client.Width}x{client.Height}, panel {height:0} DIP high: {panel} inside {frame}");
                    }
                    checkedFrames++;
                }
            }
            Assert.IsTrue(checkedFrames >= 12, "every live game is checked");

            var wuwa = DialogueAreaPlacement.Place(GameRegionProfile.Get("WuWa"), new Rectangle(0, 0, 1920, 1080), Desktop).Area;
            var parked = new System.Windows.Rect(0, 1080 - 20, 1920, 20);
            Assert.IsTrue(OverlayRegionValidator.Check(parked, new System.Windows.Rect(wuwa.X, wuwa.Y, wuwa.Width, wuwa.Height),
                System.Windows.Rect.Empty, false).HasOverlap, "left parked, the panel sits inside WuWa's frame");
        }

        // Notifying auto-start while the Start button places a frame can start translation twice.
        [TestMethod]
        public void AFramePlacedInsideAStart_StartsTranslationOnce()
        {
            var posted = new Queue<Action>();
            var host = new StartPathHost();
            var controller = new AutoStartController(host, enabled: true);
            var recheck = new GateRecheck(() => controller.OnGatesChanged(), posted.Enqueue);
            void OnChanged(AreaChange _) => recheck.Request();

            var counters = DialogueAreaStore.Counters;
            DialogueAreaStore.Counters = null;
            DialogueAreaStore.Changed += OnChanged;
            try
            {
                ClearArea();
                controller.OnGameRunningChanged(true);
                controller.OnGameForeground(true);
                Assert.AreEqual(AutoStartState.Blocked, controller.State, "no frame yet: the Region gate holds auto-start");

                host.StartFromButton();
                controller.OnUserStarted();
                while (posted.Count > 0) posted.Dequeue()();

                Assert.AreEqual(1, host.Starts, "one press, one start");
                Assert.AreEqual(AutoStartState.Translating, controller.State);
                Assert.IsFalse(controller.StartedByController, "the player's session: the game closing does not stop it");

                recheck.Request();
                recheck.Request();
                Assert.AreEqual(1, posted.Count);
            }
            finally
            {
                DialogueAreaStore.Changed -= OnChanged;
                DialogueAreaStore.Counters = counters;
                ClearArea();
            }
        }

        private sealed class StartPathHost : IAutoStartHost
        {
            public int Starts { get; private set; }
            public bool IsTranslationRunning { get; private set; }

            public StartGate FirstClosedGate() => DialogueArea.Parse(DialogueAreaStore.Region) == null ? StartGate.Region : StartGate.None;

            public bool StartThroughGates()
            {
                StartFromButton();
                return IsTranslationRunning;
            }

            public void StopTranslation() => IsTranslationRunning = false;

            public void StartFromButton()
            {
                if (IsTranslationRunning) return;
                if (DialogueArea.Parse(DialogueAreaStore.Region) == null)
                    DialogueAreaStore.Commit(new Rectangle(192, 712, 1536, 313), DialogueAreaMode.Auto, AreaOrigin.Placed, quiet: true,
                        new Rectangle(0, 0, 1920, 1080));
                Starts++;
                IsTranslationRunning = true;
            }
        }

        [TestMethod]
        public void KeepExactlyMyFrame_BringsBackTheDrawing_AndKaptionNeverWidensItAgain()
        {
            var counters = DialogueAreaStore.Counters;
            DialogueAreaStore.Counters = null;
            AreaChange? seen = null;
            void OnChanged(AreaChange c) => seen = c;
            DialogueAreaStore.Changed += OnChanged;
            try
            {
                ClearArea();
                var drawn = new Rectangle(500, 880, 900, 60);
                var widened = new Rectangle(320, 800, 1270, 210);
                DialogueAreaStore.CommitDrawing(drawn);
                Assert.AreEqual(DialogueAreaMode.Hand, DialogueAreaStore.Mode, "a drawing is a hint by default");
                DialogueAreaStore.Commit(widened, DialogueAreaMode.Hand, AreaOrigin.Widened, quiet: true);

                Assert.IsTrue(DialogueAreaStore.KeepExact(true));
                Assert.AreEqual(DialogueArea.Format(drawn), DialogueAreaStore.Region, "the frame the player drew, not Kaption's widen");
                Assert.AreEqual(DialogueAreaMode.Exact, DialogueAreaStore.Mode);
                Assert.AreEqual(AreaOrigin.Undone, seen?.Origin, "the drawing came back: counted apart from a plain choice");
                Assert.IsFalse(seen?.Quiet ?? true, "the player's own choice");

                var placed = DialogueAreaPlacement.Place(GameRegionProfile.Get("Genshin"), new Rectangle(0, 0, 1920, 1080), Desktop);
                var d = DialogueAreaReconcile.Decide(drawn, DialogueAreaStore.Mode, new Rectangle(0, 0, 1920, 1080), placed.Area, placed.Text);
                Assert.AreEqual(AreaAction.Keep, d.Action);
                Assert.IsFalse(DialogueArea.MayPlace(new PlaceContext(DialogueAreaStore.Mode, true, false, false, false, false)));
                var redrawn = new Rectangle(510, 870, 880, 70);
                DialogueAreaStore.CommitDrawing(redrawn);
                Assert.AreEqual(DialogueAreaMode.Exact, DialogueAreaStore.Mode, "a new drawing keeps the player's choice");
                Assert.AreEqual(DialogueArea.Format(redrawn), DialogueAreaStore.Region);

                Assert.IsFalse(DialogueAreaStore.KeepExact(true), "already exact: nothing changes");
                Assert.IsTrue(DialogueAreaStore.KeepExact(false));
                Assert.AreEqual(DialogueAreaMode.Hand, DialogueAreaStore.Mode, "off again: the drawing is a hint");
                Assert.AreEqual(DialogueArea.Format(redrawn), DialogueAreaStore.Region, "turning it off keeps the frame where it is");

                // A fresh drawing supersedes the original even if it matches the widened coordinates.
                DialogueAreaStore.Commit(widened, DialogueAreaMode.Hand, AreaOrigin.Widened, quiet: true);
                Assert.IsTrue(DialogueAreaStore.KeepExact(true));
                DialogueAreaStore.CommitDrawing(widened);
                Assert.IsTrue(DialogueAreaStore.KeepExact(false));
                Assert.IsTrue(DialogueAreaStore.KeepExact(true));
                Assert.AreEqual(DialogueArea.Format(widened), DialogueAreaStore.Region, "the frame drawn last");
            }
            finally
            {
                DialogueAreaStore.Changed -= OnChanged;
                DialogueAreaStore.Counters = counters;
                ClearArea();
            }
        }

        // Saving against the monitor center and restoring against the game center shifts a windowed game's panel.
        [TestMethod]
        public void ADrag_ThenAnIdleAreaChange_LeavesThePanelWhereItWasDropped()
        {
            foreach (double scale in new[] { 1.0, 1.25, 1.5 })
            {
                var monitor = new Rectangle(0, 0, 2560, 1440);
                var game = new Rectangle(100, 120, 1920, 1080);     // windowed, not in the monitor's middle
                double centre = OverlayPlacement.CentreDip(monitor, scale, game);
                Assert.AreEqual((100 + 960) / scale, centre, 1e-9, "the panel hangs from the game's window");
                double width = 1536 / scale + 200;

                double dropped = centre - width / 2 + 173.4;         // the player drags it 173 DIPs to the right of centre
                int pad = OverlayPlacement.HorizontalPadFor(dropped, centre, width);
                double again = OverlayPlacement.WindowLeft(OverlayPlacement.CentreDip(monitor, scale, game), width, pad);
                Assert.AreEqual(dropped, again, 0.5, $"no jump at {scale:0.00}");

                double oldCentre = OverlayPlacement.CentreDip(monitor, scale, null);
                int oldPad = OverlayPlacement.HorizontalPadFor(dropped, oldCentre, width);
                Assert.IsTrue(Math.Abs(OverlayPlacement.WindowLeft(centre, width, oldPad) - dropped) > 20, "the old pair disagreed");

                var moved = game with { X = game.X + 200 };
                Assert.AreEqual(dropped + 200 / scale, OverlayPlacement.WindowLeft(OverlayPlacement.CentreDip(monitor, scale, moved), width, pad), 0.5);
            }
        }

        // A window spanning monitors uses the game's center even if the frame starts on another monitor.
        [TestMethod]
        public void AGameAcrossTwoMonitors_GetsThePanelOnTheMonitorHoldingItsMiddle()
        {
            var monitors = new[] { new Rectangle(0, 0, 1920, 1080), new Rectangle(1920, 0, 1920, 1080) };
            var game = new Rectangle(1000, 0, 1920, 1080);
            var frameStart = new Point(1160, 700);
            Assert.AreEqual(1, OverlayPlacement.MonitorFor(monitors, frameStart, game), "the game's middle decides");
            Assert.AreEqual(0, OverlayPlacement.MonitorFor(monitors, frameStart, null), "a frame kept by hand: where it starts");
            Assert.AreEqual(0, OverlayPlacement.MonitorFor(monitors, frameStart, new Rectangle(0, 0, 1920, 1080)));
            Assert.AreEqual(-1, OverlayPlacement.MonitorFor(monitors, new Point(5000, 5000), new Rectangle(4000, 4000, 640, 360)), "no monitor holds either");

            // The centre is the game's on the monitor that holds it, the monitor's own on any other.
            Assert.AreEqual(1960.0, OverlayPlacement.CentreDip(monitors[1], 1.0, game), 1e-9);
            Assert.AreEqual(1920 + 960.0, OverlayPlacement.CentreDip(monitors[1], 1.0, null), 1e-9);
            Assert.AreEqual(960.0, OverlayPlacement.CentreDip(monitors[0], 1.0, game), 1e-9, "the game's middle is not on this monitor");
        }

        [TestMethod]
        public void KeepIt_EndsTheWidenNote_AndUndoneIsCountedApartFromChosen()
        {
            string dir = Path.Combine(Path.GetTempPath(), "kaption-area-3b-" + Guid.NewGuid().ToString("N"));
            var counters = DialogueAreaStore.Counters;
            var mine = new DialogueAreaCounters(g => Path.Combine(dir, g + ".json"), TimeSpan.Zero);
            DialogueAreaStore.Counters = mine;
            string game = Config.Get<string>("Game", "Genshin");
            try
            {
                ClearArea();
                var drawn = new Rectangle(500, 880, 900, 60);
                var widened = new Rectangle(320, 800, 1270, 210);

                DialogueAreaStore.CommitDrawing(drawn);
                DialogueAreaStore.Commit(widened, DialogueAreaMode.Hand, AreaOrigin.Widened, quiet: true);
                Assert.IsTrue(DialogueAreaStore.IsWidened);
                Assert.IsTrue(DialogueAreaStore.KeepExact(true));
                Assert.AreEqual(1, mine.Get(game, "areas", "undone"));
                Assert.AreEqual(0, mine.Get(game, "areas", "chosen"), "a way back is not a plain choice");
                Assert.IsFalse(DialogueAreaStore.IsWidened);

                Assert.IsTrue(DialogueAreaStore.KeepExact(false));
                Assert.IsTrue(DialogueAreaStore.KeepExact(true));
                Assert.AreEqual(2, mine.Get(game, "areas", "chosen"));
                Assert.AreEqual(1, mine.Get(game, "areas", "undone"));

                // Accepting a wider frame removes undo but leaves the frame as a hint.
                DialogueAreaStore.CommitDrawing(drawn);
                DialogueAreaStore.KeepExact(false);
                DialogueAreaStore.Commit(widened, DialogueAreaMode.Hand, AreaOrigin.Widened, quiet: true);
                Assert.IsTrue(DialogueAreaStore.KeepWidened());
                Assert.IsFalse(DialogueAreaStore.IsWidened, "the Start card's note goes");
                Assert.AreEqual(DialogueArea.Format(widened), DialogueAreaStore.Region, "the frame itself is untouched");
                Assert.AreEqual(DialogueAreaMode.Hand, DialogueAreaStore.Mode, "still a hint");
                Assert.AreEqual(1, mine.Get(game, "areas", DialogueAreaCounters.KeptWidened));
                Assert.IsFalse(DialogueAreaStore.KeepWidened(), "nothing left to keep");

                Assert.IsTrue(DialogueAreaStore.KeepExact(true));
                Assert.AreEqual(DialogueArea.Format(widened), DialogueAreaStore.Region);
                Assert.AreEqual(1, mine.Get(game, "areas", "undone"), "no second way back was counted");

                // Suppress repeat warnings only for the same drawing.
                DialogueAreaStore.KeepExact(false);
                DialogueAreaStore.KeepMine();
                Assert.IsTrue(DialogueAreaStore.IsKeptMine);
                DialogueAreaStore.CommitDrawing(drawn);
                Assert.IsFalse(DialogueAreaStore.IsKeptMine);
            }
            finally
            {
                DialogueAreaStore.Counters = counters;
                ClearArea();
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        }

        // Window detection runs off the UI thread. Discard its result if the game or drawing changed meanwhile.
        [TestMethod]
        public void ALookupStartedBeforeAGameSwitch_IsNotCurrentWhenItComesBack()
        {
            string game = Config.Get<string>("Game", "Genshin");
            var counters = DialogueAreaStore.Counters;
            DialogueAreaStore.Counters = null;
            try
            {
                ClearArea();
                Config.Set("Game", "Genshin");
                DialogueAreaStore.Commit(new Rectangle(192, 712, 1536, 313), DialogueAreaMode.Auto, AreaOrigin.Placed, quiet: true);
                var before = AreaSnapshot.Take();
                Assert.IsTrue(before.IsCurrent, "nothing happened meanwhile");

                Config.Set("Game", "StarRail");
                Assert.IsFalse(before.IsCurrent, "another game was picked: its answer is for the old one");
                Config.Set("Game", "Genshin");
                Assert.IsTrue(before.IsCurrent, "and back");

                DialogueAreaStore.CommitDrawing(new Rectangle(500, 880, 900, 60));
                Assert.IsFalse(before.IsCurrent, "a drawing made meanwhile is newer");
            }
            finally
            {
                Config.Set("Game", game);
                DialogueAreaStore.Counters = counters;
                ClearArea();
            }
        }

        // Bind the cached placement to its window so another window cannot reuse it.
        [TestMethod]
        public void AnOutsidePlacement_MarksTheCaches_ForThatWindowOnly()
        {
            var follow = new DialogueAreaFollow();
            var watch = new DialogueAreaWatch();
            var a = new Rectangle(0, 0, 1920, 1080);
            var b = new Rectangle(100, 100, 1280, 720);
            follow.MarkPlaced(a);
            watch.MarkDecided(a);

            DialogueArea.SyncCaches(new AreaChange("1,1,1,1", DialogueAreaMode.Auto, AreaOrigin.Placed, false, b), follow, watch);
            Assert.IsTrue(follow.IsPlacedFor(b));
            Assert.IsFalse(follow.IsPlacedFor(a), "the window it moved away from is not current any more");
            for (int i = 0; i < DialogueAreaWatch.StableProbes; i++)
                Assert.AreEqual(WatchStep.Wait, watch.Observe(GameWindowState.Found, b), "b was decided for: not asked again");
            for (int i = 0; i < DialogueAreaWatch.StableProbes; i++)
                Assert.AreEqual(i < DialogueAreaWatch.StableProbes - 1 ? WatchStep.Wait : WatchStep.Ready, watch.Observe(GameWindowState.Found, a),
                    "a is a new window for the watch");

            DialogueArea.SyncCaches(new AreaChange("1,1,1,1", DialogueAreaMode.Hand, AreaOrigin.Drawn, false, default), follow, watch);
            Assert.IsFalse(follow.IsPlacedFor(b));
        }

        private static void ClearArea()
        {
            foreach (string key in new[] { DialogueAreaStore.RegionKey, DialogueAreaStore.ModeKey, DialogueAreaStore.FilledKey,
                                           DialogueAreaStore.WidenedKey, DialogueAreaStore.PreviousKey, DialogueAreaStore.AcceptedKey })
                Config.Set(key, "");
        }
    }
}
