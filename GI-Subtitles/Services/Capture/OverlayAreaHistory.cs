using System;
using System.Collections.Generic;
using System.Drawing;

namespace GI_Subtitles.Services.Capture
{
    /// <summary>
    /// Composition can lag layout by a frame. Mask all areas seen this tick and fresh ones from the previous tick.
    /// Expire older positions so the mask does not cover game text.
    /// </summary>
    public sealed class OverlayAreaHistory
    {
        private readonly int _freshMs;
        private OverlayAreaHistory _panels;

        private List<Rectangle> _thisTick = new();
        private List<Rectangle> _lastTick = new();
        private long _thisTickAt = long.MinValue;
        private long _lastTickAt = long.MinValue;

        public OverlayAreaHistory(int freshMs)
        {
            _freshMs = Math.Max(0, freshMs);
        }

        public void NextTick()
        {
            _panels?.NextTick();
            (_lastTick, _thisTick) = (_thisTick, _lastTick);
            _lastTickAt = _thisTickAt;
            _thisTick.Clear();
            _thisTickAt = long.MinValue;
        }

        // A quick translation takes a new picture without the subtitle window.
        // Keep its old positions separate from hints and popups, even when they overlap.
        public void ObservePanel(Rectangle panel, long atMs)
        {
            _panels ??= new(_freshMs);
            _panels._thisTickAt = atMs;
            if (!_panels._thisTick.Contains(panel)) _panels._thisTick.Add(panel);
        }

        public IReadOnlyList<Rectangle> Observe(IReadOnlyList<Rectangle> now, long atMs, bool withoutPanel = false)
        {
            var before = Join(Fresh(_lastTickAt, atMs) ? _lastTick : null, _thisTick);
            _thisTickAt = atMs;
            if (now != null)
                for (int i = 0; i < now.Count; i++)
                    if (!_thisTick.Contains(now[i])) _thisTick.Add(now[i]);
            return withoutPanel || _panels == null ? before : _panels.WithRecent(before, atMs);
        }

        /// <summary>
        /// One-off reads may need both recent ticks and must
        /// leave the capture history unchanged.
        /// </summary>
        public IReadOnlyList<Rectangle> Recent(long atMs) =>
            Join(Fresh(_lastTickAt, atMs) ? _lastTick : null, Fresh(_thisTickAt, atMs) ? _thisTick : null);

        public IReadOnlyList<Rectangle> WithRecent(IReadOnlyList<Rectangle> now, long atMs, bool withoutPanel = false)
        {
            if (!withoutPanel && _panels != null) now = _panels.WithRecent(now, atMs);
            var recent = Recent(atMs);
            if (recent.Count == 0) return now ?? Array.Empty<Rectangle>();
            var all = new List<Rectangle>((now?.Count ?? 0) + recent.Count);
            if (now != null) all.AddRange(now);
            for (int i = 0; i < recent.Count; i++)
                if (!all.Contains(recent[i])) all.Add(recent[i]);
            return all;
        }

        // Discard timestamps if the clock moved backwards.
        private bool Fresh(long tickAt, long atMs) => tickAt != long.MinValue && atMs >= tickAt && atMs - tickAt <= _freshMs;

        private static IReadOnlyList<Rectangle> Join(List<Rectangle> first, List<Rectangle> second)
        {
            int count = (first?.Count ?? 0) + (second?.Count ?? 0);
            if (count == 0) return Array.Empty<Rectangle>();
            var joined = new List<Rectangle>(count);
            if (first != null) joined.AddRange(first);
            if (second != null) joined.AddRange(second);
            return joined;
        }
    }
}
