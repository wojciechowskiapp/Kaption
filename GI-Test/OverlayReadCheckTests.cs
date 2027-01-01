using System;
using System.Drawing;
using System.Linq;
using GI_Subtitles.Services.Capture;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // Allow overlap only with proof that the reader excludes the overlay.
    [TestClass]
    public class OverlayReadCheckTests
    {
        private sealed class World : IOverlayReadHost
        {
            public long Now;
            public bool StripCanBeDrawn = true;
            public bool HidingWorks = true;
            public bool HidesFromGdiToo;
            public bool ReaderIsPlainCopy { get; init; }
            /// <summary>Frames that pass before a show or hide request takes effect.</summary>
            public int ApplyAfterFrames;
            public bool LiftRefused;
            public bool FramesArrive = true;
            /// <summary>Frames still to come before they stop arriving (null = no end).</summary>
            public int? FramesLeft;
            public Rectangle? Area = new Rectangle(100, 50, StripCode.Width, StripCode.Height);
            public Action<World> OnHide;
            /// <summary>Frames (counted from the last request) in which the strip shows whatever the hiding says.</summary>
            public Func<int, bool> ShowsAnyway;
            /// <summary>Frames (counted from the last request) that are new pictures the reader could not hand over.</summary>
            public Func<int, bool> Unreadable;
            public Action<World> OnFrame;
            // The strip can fade or be covered without moving.
            public bool Covered;

            public bool Hidden;
            /// <summary>The overlay starts out hidden from the reader, as after an earlier run.</summary>
            public bool StartHidden { set { Hidden = value; _effectiveHidden = value; } }
            public bool StripDrawn;
            public int HideRequests;
            private long _frame = 1;
            private int _framesSinceRequest;
            public int FramesSinceRequest => _framesSinceRequest;
            private bool _effectiveHidden;
            private bool _pending;

            public long NowMs => Now;

            public void ShowStrip(bool shown) => StripDrawn = shown && StripCanBeDrawn;

            public bool SetHidden(bool hidden)
            {
                if (!hidden && LiftRefused) return false;
                if (hidden) { HideRequests++; OnHide?.Invoke(this); }
                Hidden = hidden;
                _framesSinceRequest = 0;
                _pending = true;
                Settle();
                return true;
            }

            private void Settle()
            {
                if (_pending && _framesSinceRequest >= ApplyAfterFrames)
                {
                    _effectiveHidden = Hidden && HidingWorks;
                    _pending = false;
                }
            }

            public Rectangle? StripArea() => Area;

            public StripLook ReadThroughReader(Rectangle area)
            {
                if (Unreadable != null && Unreadable(_framesSinceRequest)) return new StripLook(StripSight.NoFrame, _frame);
                bool forced = ShowsAnyway != null && ShowsAnyway(_framesSinceRequest);
                bool seen = StripDrawn && !Covered && Area == area && (!_effectiveHidden || forced);
                return new StripLook(seen ? StripSight.Seen : StripSight.NotSeen, _frame);
            }

            public StripSight ReadThroughGdi(Rectangle area) =>
                StripDrawn && !Covered && Area == area && !(_effectiveHidden && HidesFromGdiToo) ? StripSight.Seen : StripSight.NotSeen;

            public void Wait()
            {
                Now += 8;
                if (FramesLeft == 0) FramesArrive = false;
                if (!FramesArrive) return;
                if (FramesLeft > 0) FramesLeft--;
                _frame++;
                _framesSinceRequest++;
                Settle();
                OnFrame?.Invoke(this);
            }
        }

        [TestMethod]
        public void Out_of_the_readers_frames_and_still_on_screen_is_proven()
        {
            var world = new World();
            OverlayReadResult result = OverlayReadCheck.Run(world);
            Assert.AreEqual(OverlayReadState.OutOfFrame, result.State, result.Reason);
            Assert.AreEqual(3, result.VerdictFrames.Count);
            Assert.IsTrue(result.VerdictFrames.All(f => f > result.SwitchFrame), "only frames taken after the switch count");
            Assert.AreEqual(3, result.VerdictFrames.Distinct().Count(), "three different frames, not one read three times");
            Assert.IsFalse(world.StripDrawn, "the strip is taken off again");
            Assert.IsTrue(world.Hidden, "the overlay is left hidden from the reader");
        }

        // On a laptop with two graphics cards the reader is the plain screen copy, so no second copy can vouch for the strip.
        [TestMethod]
        public void A_plain_copy_is_proven_by_the_strip_coming_back()
        {
            var world = new World { ReaderIsPlainCopy = true, HidesFromGdiToo = true };
            OverlayReadResult result = OverlayReadCheck.Run(world);
            Assert.AreEqual(OverlayReadState.OutOfFrame, result.State, result.Reason);

            world = new World { ReaderIsPlainCopy = true, HidesFromGdiToo = true, OnHide = w => w.Covered = true };
            Assert.AreEqual(OverlayReadState.Unknown, OverlayReadCheck.Run(world).State, "a window that covered the strip is no proof");

            world = new World { ReaderIsPlainCopy = true, HidingWorks = false };
            Assert.AreEqual(OverlayReadState.InFrame, OverlayReadCheck.Run(world).State);
        }

        [TestMethod]
        public void Hiding_that_takes_a_while_still_passes()
        {
            var world = new World { ApplyAfterFrames = 20 };
            Assert.AreEqual(OverlayReadState.OutOfFrame, OverlayReadCheck.Run(world).State);
        }

        [TestMethod]
        public void An_overlay_that_stays_in_the_frames_is_in_frame()
        {
            var world = new World { HidingWorks = false };
            OverlayReadResult result = OverlayReadCheck.Run(world);
            Assert.AreEqual(OverlayReadState.InFrame, result.State, result.Reason);
            Assert.IsFalse(world.StripDrawn);
        }

        [TestMethod]
        public void A_strip_that_is_never_seen_proves_nothing()
        {
            var world = new World { StripCanBeDrawn = false };
            Assert.AreEqual(OverlayReadState.Unknown, OverlayReadCheck.Run(world).State);
        }

        [TestMethod]
        public void An_overlay_windows_will_not_show_again_proves_nothing()
        {
            var world = new World { StartHidden = true, LiftRefused = true };
            Assert.AreEqual(OverlayReadState.Unknown, OverlayReadCheck.Run(world).State);
        }

        [TestMethod]
        public void Without_new_frames_nothing_is_known()
        {
            var world = new World { FramesArrive = false };
            Assert.AreEqual(OverlayReadState.Unknown, OverlayReadCheck.Run(world).State);
        }

        [TestMethod]
        public void Frames_that_stop_after_the_switch_do_not_count_as_gone()
        {
            // Repeating the last frame after a switch gives no new evidence.
            var world = new World();
            world.OnHide = w => w.FramesArrive = false;
            OverlayReadResult result = OverlayReadCheck.Run(world);
            Assert.AreEqual(OverlayReadState.Unknown, result.State, result.Reason);
        }

        [TestMethod]
        public void Too_few_new_frames_after_the_switch_prove_nothing()
        {
            // Two clean frames fall short of the required three but do not prove the strip visible either.
            var world = new World();
            world.OnHide = w => w.FramesLeft = 2;
            OverlayReadResult result = OverlayReadCheck.Run(world);
            Assert.AreEqual(OverlayReadState.Unknown, result.State, result.Reason);
        }

        [TestMethod]
        public void A_window_that_moved_after_the_control_is_not_taken_for_gone()
        {
            var world = new World { HidingWorks = false };
            world.OnHide = w => { if (w.HideRequests == 1) w.Area = new Rectangle(140, 54, StripCode.Width, StripCode.Height); };
            OverlayReadResult result = OverlayReadCheck.Run(world);
            Assert.AreEqual(OverlayReadState.InFrame, result.State, result.Reason);
            Assert.AreEqual(1, result.Restarts);
        }

        [TestMethod]
        public void A_window_that_moved_once_is_checked_again_at_its_new_place()
        {
            var world = new World();
            world.OnHide = w => { if (w.HideRequests == 1) w.Area = new Rectangle(140, 54, StripCode.Width, StripCode.Height); };
            OverlayReadResult result = OverlayReadCheck.Run(world);
            Assert.AreEqual(OverlayReadState.OutOfFrame, result.State, result.Reason);
            Assert.AreEqual(1, result.Restarts);
        }

        [TestMethod]
        public void A_window_that_keeps_moving_proves_nothing()
        {
            var world = new World();
            world.OnHide = w => w.Area = new Rectangle(100 + 10 * w.HideRequests, 50, StripCode.Width, StripCode.Height);
            OverlayReadResult result = OverlayReadCheck.Run(world);
            Assert.AreEqual(OverlayReadState.Unknown, result.State, result.Reason);
        }

        [TestMethod]
        public void A_window_that_went_away_after_the_control_proves_nothing()
        {
            var world = new World { HidingWorks = false };
            world.OnHide = w => w.Area = null;
            Assert.AreEqual(OverlayReadState.Unknown, OverlayReadCheck.Run(world).State);
        }

        [TestMethod]
        public void A_strip_taken_away_after_the_control_is_not_taken_for_gone()
        {
            // A missing strip in both captures can mean the app stopped drawing it.
            var world = new World { HidingWorks = false };
            world.OnHide = w => w.StripDrawn = false;
            OverlayReadResult result = OverlayReadCheck.Run(world);
            Assert.AreEqual(OverlayReadState.Unknown, result.State, result.Reason);
        }

        [TestMethod]
        public void A_strip_covered_while_the_reader_is_watched_proves_nothing()
        {
            // Coverage or fading can coincide with the hide request.
            // The plain capture must confirm the strip stayed visible.
            foreach (int? backAfter in new int?[] { null, 4 })
            {
                var world = new World { HidingWorks = false };
                world.OnFrame = w => { if (w.Hidden) w.Covered = backAfter == null || w.FramesSinceRequest < backAfter; };
                OverlayReadResult result = OverlayReadCheck.Run(world);
                Assert.AreNotEqual(OverlayReadState.OutOfFrame, result.State, result.Reason);
                Assert.AreEqual(1, world.HideRequests, "no second try that could pass by repeating itself");
            }
        }

        [TestMethod]
        public void A_strip_that_a_plain_screen_copy_misses_too_proves_nothing()
        {
            // Windows may hide the overlay from every capture, leaving no independent evidence.
            foreach (int late in new[] { 0, 6 })
            {
                var world = new World { HidesFromGdiToo = true, ApplyAfterFrames = late };
                OverlayReadResult result = OverlayReadCheck.Run(world);
                Assert.AreEqual(OverlayReadState.Unknown, result.State, result.Reason);
                Assert.AreEqual(1, world.HideRequests, "no second try that could pass by repeating itself");
            }
        }

        [TestMethod]
        public void A_frame_that_shows_the_strip_starts_the_count_again()
        {
            // Frames 1 and 2 after the request are clean, frame 3 shows the strip once more, then it stays gone.
            var world = new World { ShowsAnyway = sinceRequest => sinceRequest == 3 };
            OverlayReadResult result = OverlayReadCheck.Run(world);
            Assert.AreEqual(OverlayReadState.OutOfFrame, result.State, result.Reason);
            long first = result.VerdictFrames[0];
            CollectionAssert.AreEqual(new[] { first, first + 1, first + 2 }, result.VerdictFrames.ToArray(), "three frames in a row");
            Assert.IsTrue(first - result.SwitchFrame > 3, "the clean frames before the one that showed the strip do not count");
        }

        [TestMethod]
        public void A_new_picture_that_could_not_be_read_starts_the_count_again()
        {
            // A dropped frame breaks the sequence because it may have shown the strip.
            var world = new World { Unreadable = sinceRequest => sinceRequest == 2 };
            world.OnHide = w => w.FramesLeft = 4;
            OverlayReadResult result = OverlayReadCheck.Run(world);
            Assert.AreEqual(OverlayReadState.Unknown, result.State, "clean, unread, clean, clean: " + result.Reason);

            world = new World { Unreadable = sinceRequest => sinceRequest == 2 };
            result = OverlayReadCheck.Run(world);
            Assert.AreEqual(OverlayReadState.OutOfFrame, result.State, result.Reason);
            Assert.IsTrue(result.VerdictFrames.All(f => f - result.SwitchFrame > 2), "only frames after the unread one count");

            // The last readable picture still showed the strip, but the one after it is unknown: ask again later.
            world = new World { HidingWorks = false, Unreadable = sinceRequest => sinceRequest == 2 };
            world.OnHide = w => w.FramesLeft = 2;
            result = OverlayReadCheck.Run(world);
            Assert.AreEqual(OverlayReadState.Unknown, result.State, "seen, unread, nothing more: " + result.Reason);
        }

        [TestMethod]
        public void The_whole_check_gives_up_after_its_time_limit()
        {
            // Each of the two switches takes most of a second, and together they are over the limit for the whole check.
            var world = new World { ApplyAfterFrames = 115, StartHidden = true };
            var limits = new OverlayReadLimits { StepMs = 1000, TotalMs = 1200 };
            OverlayReadResult result = OverlayReadCheck.Run(world, limits);
            Assert.AreEqual(OverlayReadState.Unknown, result.State, result.Reason);
            Assert.IsTrue(result.ElapsedMs <= limits.TotalMs + 50, $"stopped at {result.ElapsedMs} ms");
            Assert.IsFalse(world.StripDrawn);
        }

        private static byte[] Strip((byte B, byte G, byte R) left, (byte B, byte G, byte R) right)
        {
            var pixels = new byte[StripCode.Width * StripCode.Height * 4];
            for (int y = 0; y < StripCode.Height; y++)
            for (int x = 0; x < StripCode.Width; x++)
            {
                var c = x < StripCode.Width / 2 ? left : right;
                int i = (y * StripCode.Width + x) * 4;
                pixels[i] = c.B; pixels[i + 1] = c.G; pixels[i + 2] = c.R; pixels[i + 3] = 255;
            }
            return pixels;
        }

        [TestMethod]
        public void The_strip_is_magenta_then_cyan()
        {
            Assert.IsTrue(StripCode.Matches(Strip((255, 0, 255), (255, 255, 0)), StripCode.Width, StripCode.Height));
            Assert.IsTrue(StripCode.Matches(Strip((236, 22, 240), (241, 233, 18)), StripCode.Width, StripCode.Height), "a little off is still the strip");
        }

        [TestMethod]
        public void Anything_else_is_not_the_strip()
        {
            Assert.IsFalse(StripCode.Matches(Strip((0, 200, 0), (0, 200, 0)), StripCode.Width, StripCode.Height), "the game's picture");
            Assert.IsFalse(StripCode.Matches(Strip((255, 255, 0), (255, 0, 255)), StripCode.Width, StripCode.Height), "the halves the other way round");
            Assert.IsFalse(StripCode.Matches(Strip((255, 0, 255), (128, 128, 128)), StripCode.Width, StripCode.Height), "one half only");
            Assert.IsFalse(StripCode.Matches(Strip((255, 0, 255), (255, 0, 255)), StripCode.Width, StripCode.Height), "magenta all over");
            Assert.IsFalse(StripCode.Matches(new byte[12], StripCode.Width, StripCode.Height), "too few pixels");
        }
    }
}
