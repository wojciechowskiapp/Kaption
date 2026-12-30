using System.Drawing;

namespace GI_Subtitles.Services.Detection
{
    public enum AreaAction
    {
        Keep,
        Place,
        Widen,
        /// <summary>Defer until the game window appears, before its first read.</summary>
        Wait,
    }

    public enum AreaVerdict { None, Moved, Fits, CutsText, TooBig, Elsewhere, OutsideGame, Exact, NoWindow }

    public readonly record struct AreaDecision(AreaAction Action, Rectangle Area, AreaVerdict Verdict);

    public static class DialogueAreaReconcile
    {
        public const double TooBigBlockFactor = 2.5;

        public const double TooBigClientShare = 0.6;

        public static AreaDecision Decide(Rectangle? saved, DialogueAreaMode mode, Rectangle? client, Rectangle block, Rectangle text)
        {
            if (saved is not Rectangle s)
                return client == null ? new(AreaAction.Wait, default, AreaVerdict.NoWindow) : new(AreaAction.Place, block, AreaVerdict.None);
            if (mode == DialogueAreaMode.Exact) return new(AreaAction.Keep, s, AreaVerdict.Exact);
            if (client is not Rectangle c) return new(AreaAction.Wait, s, AreaVerdict.NoWindow);

            if (mode == DialogueAreaMode.Auto)
                return s == block ? new(AreaAction.Keep, s, AreaVerdict.Fits) : new(AreaAction.Place, block, AreaVerdict.Moved);

            // Check containment first.
            // A large off-centre drawing can still contain all the text.
            if (s.Contains(text))
            {
                long area = (long)s.Width * s.Height;
                bool tooBig = (s.Contains(block) && area > TooBigBlockFactor * block.Width * block.Height)
                              || area > TooBigClientShare * c.Width * c.Height;
                return new(AreaAction.Keep, s, tooBig ? AreaVerdict.TooBig : AreaVerdict.Fits);
            }
            if (!block.Contains(Centre(s)))
                return new(AreaAction.Keep, s, s.IntersectsWith(c) ? AreaVerdict.Elsewhere : AreaVerdict.OutsideGame);

            // Expand only edges that cut text.
            // Moving the top edge also moves the subtitle panel.
            return new(AreaAction.Widen, Rectangle.Union(s, text), AreaVerdict.CutsText);
        }

        private static Point Centre(Rectangle r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);
    }
}
