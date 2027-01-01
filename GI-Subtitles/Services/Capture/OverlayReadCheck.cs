using System;
using System.Collections.Generic;
using System.Drawing;

namespace GI_Subtitles.Services.Capture
{
    public enum OverlayReadState
    {
        /// <summary>Nothing was proven either way: treat the overlay as readable.</summary>
        Unknown,
        InFrame,
        OutOfFrame,
    }

    public enum StripSight
    {
        NoFrame,
        Seen,
        NotSeen,
    }

    /// <summary>Only a fresh desktop picture advances the counter.</summary>
    public readonly record struct StripLook(StripSight Sight, long Frame);

    public interface IOverlayReadHost
    {
        long NowMs { get; }
        void ShowStrip(bool shown);
        /// <summary>Exclusion must leave the strip visible in a plain screen copy.</summary>
        bool SetHidden(bool hidden);
        /// <summary>The strip's place in screen pixels now; null while the overlay window is not on screen.</summary>
        Rectangle? StripArea();
        StripLook ReadThroughReader(Rectangle area);
        StripSight ReadThroughGdi(Rectangle area);
        /// <summary>The reader is that plain copy itself: only the strip's return shows that hiding took it away and nothing covered it.</summary>
        bool ReaderIsPlainCopy => false;
        void Wait();
    }

    public sealed class OverlayReadLimits
    {
        public int StepMs { get; init; } = 1000;
        public int TotalMs { get; init; } = 3000;
        public int CleanFrames { get; init; } = 3;
        public int MaxRestarts { get; init; } = 2;
    }

    public sealed record OverlayReadResult(
        OverlayReadState State,
        string Reason,
        int Restarts,
        long ElapsedMs,
        long SwitchFrame,
        IReadOnlyList<long> VerdictFrames);

    /// <summary>
    /// Verify exclusion in captured pixels. A successful Windows call alone proves nothing.
    /// </summary>
    public static class OverlayReadCheck
    {
        public static OverlayReadResult Run(IOverlayReadHost host, OverlayReadLimits limits = null)
        {
            ArgumentNullException.ThrowIfNull(host);
            var run = new Attempt(host, limits ?? new OverlayReadLimits());
            try
            {
                for (int restarts = 0; ; restarts++)
                {
                    Verdict verdict = run.Once();
                    if (verdict.StartOver && restarts < run.Limits.MaxRestarts) continue;
                    if (verdict.StartOver)
                        verdict = Verdict.Of(OverlayReadState.Unknown, "the overlay window kept moving or was not on screen");
                    return new OverlayReadResult(verdict.State, verdict.Reason, restarts,
                        host.NowMs - run.StartedMs, verdict.SwitchFrame, verdict.Frames ?? Array.Empty<long>());
                }
            }
            finally
            {
                host.ShowStrip(false);
            }
        }

        private readonly record struct Verdict(bool StartOver, OverlayReadState State, string Reason, long SwitchFrame, long[] Frames)
        {
            public static Verdict Again => new(true, OverlayReadState.Unknown, null, 0, null);
            public static Verdict Of(OverlayReadState state, string reason) => new(false, state, reason, 0, null);
            public static Verdict Out(long switchFrame, List<long> frames) =>
                new(false, OverlayReadState.OutOfFrame, "the reader missed the strip while a plain screen copy showed it", switchFrame, frames.ToArray());
        }

        private enum Waited { Reached, StillTheOtherWay, NoNewFrame, Moved, OutOfTime, NotOnScreen }

        private sealed class Attempt
        {
            private readonly IOverlayReadHost _host;
            public OverlayReadLimits Limits { get; }
            public long StartedMs { get; }

            public Attempt(IOverlayReadHost host, OverlayReadLimits limits)
            {
                _host = host;
                Limits = limits;
                StartedMs = host.NowMs;
            }

            public Verdict Once()
            {
                _host.ShowStrip(true);
                if (!_host.SetHidden(false))
                    return Verdict.Of(OverlayReadState.Unknown, "Windows would not show the overlay to screen reads, so the strip cannot be checked");
                Rectangle? place = _host.StripArea();
                if (place == null) return Verdict.Again;
                Rectangle area = place.Value;
                var frames = new List<long>();

                // First confirm the reader can see the strip on this monitor.
                switch (Until(area, wantSeen: true, 1, onScreenToo: false, frames, out _))
                {
                    case Waited.Reached: break;
                    case Waited.Moved: return Verdict.Again;
                    case Waited.OutOfTime: return TookTooLong();
                    case Waited.NoNewFrame: return Verdict.Of(OverlayReadState.Unknown, "the reader gave no new frame");
                    case Waited.StillTheOtherWay:
                        return Verdict.Of(OverlayReadState.Unknown, _host.ReadThroughGdi(area) == StripSight.Seen
                            ? "the reader never saw the strip although it is on the screen: the overlay is still kept out of the reader's frames"
                            : "the reader never saw the strip and a plain screen copy does not show it either: it is not drawn there, or something covers it");
                    default: return Verdict.Of(OverlayReadState.Unknown, "the reader never saw the strip");
                }

                // Each miss counts only while a plain screen copy still sees the strip.
                // Otherwise it may just be covered.
                _host.SetHidden(true);
                switch (Until(area, wantSeen: false, Limits.CleanFrames, onScreenToo: !_host.ReaderIsPlainCopy, frames, out long switchFrame))
                {
                    case Waited.Reached: break;
                    case Waited.Moved: return Verdict.Again;
                    case Waited.OutOfTime: return TookTooLong();
                    case Waited.NoNewFrame: return Verdict.Of(OverlayReadState.Unknown, "too few new frames after the overlay was taken out");
                    case Waited.NotOnScreen:
                        return Verdict.Of(OverlayReadState.Unknown,
                            "no proof the strip was on screen while the reader missed it: a plain screen copy does not show it either");
                    default: return Verdict.Of(OverlayReadState.InFrame, "the reader still sees the strip");
                }
                if (_host.ReaderIsPlainCopy)
                {
                    if (!_host.SetHidden(false) || Until(area, wantSeen: true, 1, onScreenToo: false, frames, out _) != Waited.Reached)
                        return Verdict.Of(OverlayReadState.Unknown, "the strip did not come back, so something else may have covered it");
                    // The proof is about the window as it is left: hidden, in fresh pictures.
                    if (!_host.SetHidden(true) || Until(area, wantSeen: false, Limits.CleanFrames, onScreenToo: false, frames, out switchFrame) != Waited.Reached)
                        return Verdict.Of(OverlayReadState.Unknown, "the overlay was not hidden again");
                }
                return _host.StripArea() == area ? Verdict.Out(switchFrame, frames) : Verdict.Again;
            }

            private static Verdict TookTooLong() => Verdict.Of(OverlayReadState.Unknown, "the check took too long");

            // Discard the first frame because composition may predate the switch. Count each new picture once.
            // An unreadable picture breaks the streak.
            private Waited Until(Rectangle area, bool wantSeen, int count, bool onScreenToo, List<long> frames, out long switchFrame)
            {
                frames.Clear();
                switchFrame = _host.ReadThroughReader(area).Frame;
                long last = switchFrame;
                bool otherWay = false;
                long stepStarted = _host.NowMs;
                while (true)
                {
                    _host.Wait();
                    long now = _host.NowMs;
                    if (now - StartedMs > Limits.TotalMs) return Waited.OutOfTime;
                    if (now - stepStarted > Limits.StepMs)
                        return otherWay ? Waited.StillTheOtherWay : Waited.NoNewFrame;
                    if (_host.StripArea() != area) return Waited.Moved;

                    StripLook look = _host.ReadThroughReader(area);
                    // A failed read can carry the number of the picture before it.
                    if (look.Sight == StripSight.NoFrame)
                    {
                        last = Math.Max(last, look.Frame);
                        frames.Clear();
                        otherWay = false;
                        continue;
                    }
                    if (look.Frame <= last) continue;
                    last = look.Frame;
                    otherWay = (look.Sight == StripSight.Seen) != wantSeen;
                    if (otherWay)
                    {
                        frames.Clear();
                        continue;
                    }
                    if (onScreenToo && _host.ReadThroughGdi(area) != StripSight.Seen) return Waited.NotOnScreen;
                    frames.Add(look.Frame);
                    if (frames.Count >= count) return Waited.Reached;
                }
            }
        }
    }

    /// <summary>
    /// Two adjacent colours in a 16×4 device-pixel strip
    /// distinguish the marker from game scenery.
    /// </summary>
    public static class StripCode
    {
        public const int Width = 16, Height = 4;
        // Colour filters can shift channel values.
        private const int Tolerance = 48;

        public static bool Matches(ReadOnlySpan<byte> bgra, int width, int height)
        {
            if (width != Width || height != Height || bgra.Length < Width * Height * 4) return false;
            // Inner pixels only: the outermost ones may be blended with what is beside the strip.
            for (int y = 1; y < Height - 1; y++)
            for (int x = 2; x < Width / 2 - 2; x++)
            {
                if (!Near(bgra, x, y, 255, 0, 255)) return false;
                if (!Near(bgra, x + Width / 2, y, 255, 255, 0)) return false;
            }
            return true;
        }

        private static bool Near(ReadOnlySpan<byte> bgra, int x, int y, int b, int g, int r)
        {
            int i = (y * Width + x) * 4;
            return Math.Abs(bgra[i] - b) <= Tolerance && Math.Abs(bgra[i + 1] - g) <= Tolerance && Math.Abs(bgra[i + 2] - r) <= Tolerance;
        }
    }
}
