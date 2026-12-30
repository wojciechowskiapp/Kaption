using System;
using System.Collections.Generic;
using System.Drawing;
using GI_Subtitles.Services.Answers;
using GI_Subtitles.Services.Assist;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Stamina;

namespace GI_Subtitles.Services.Hints
{
    public enum HintPlace
    {
        Left,
        Top,
    }

    // Compact sheets omit the header and footer.
    public readonly record struct HintPlaced(HintPlace Place, bool Compact, Rectangle Bounds);

    // Use physical pixels on one monitor and a scale in pixels per DIP.
    // Outside the game, use the translation monitor's work area.
    public readonly record struct HintScene(Rectangle Client, Rectangle Dialogue, IReadOnlyList<Rectangle> KeepClear, double Scale);

    // Try both sizes and positions. Hide the card if it would cover
    // dialogue, subtitles or any reading area.
    public static class HintPlacement
    {
        /// <summary>DIPs from the client's left edge.</summary>
        public const double EdgeDip = 16;
        /// <summary>DIPs between the card's bottom and the top of the dialogue area.</summary>
        public const double AboveDialogueDip = 24;
        /// <summary>The card keeps this many DIPs away from everything it must not touch.</summary>
        public const double ClearDip = 8;
        // Leave the upper left clear for the game's quest tracker.
        public const double LeftTopLimit = 0.42;
        /// <summary>The top place's top edge, as a share of the client's height.</summary>
        public const double TopShare = 0.04;

        public const string LeftName = "left", TopName = "top";

        public static HintPlace ParsePlace(string saved) =>
            string.Equals(saved?.Trim(), TopName, StringComparison.OrdinalIgnoreCase) ? HintPlace.Top : HintPlace.Left;

        public static string NameOf(HintPlace place) => place == HintPlace.Top ? TopName : LeftName;

        public static bool TryPlace(in HintScene scene, HintPlace first, Size full, Size compact, out HintPlaced placed)
        {
            HintPlace second = first == HintPlace.Left ? HintPlace.Top : HintPlace.Left;
            return TryAt(scene, first, full, compact, out placed) || TryAt(scene, second, full, compact, out placed);
        }

        // Keep a visible card in place until something overlaps it.
        public static bool TryKeep(in HintScene scene, HintPlaced current, Size full, Size compact, out HintPlaced placed)
        {
            placed = current;
            return IsClear(scene, current.Bounds) || TryPlace(scene, current.Place, full, compact, out placed);
        }

        private static bool TryAt(in HintScene scene, HintPlace place, Size full, Size compact, out HintPlaced placed)
        {
            if (TryBounds(scene, place, full, out Rectangle bounds))
            {
                placed = new HintPlaced(place, false, bounds);
                return true;
            }
            if (!compact.IsEmpty && TryBounds(scene, place, compact, out bounds))
            {
                placed = new HintPlaced(place, true, bounds);
                return true;
            }
            placed = default;
            return false;
        }

        private static bool TryBounds(in HintScene scene, HintPlace place, Size card, out Rectangle bounds)
        {
            bounds = Rectangle.Empty;
            Rectangle client = scene.Client;
            if (card.Width <= 0 || card.Height <= 0 || client.Width <= 0 || client.Height <= 0 || !(scene.Scale > 0)) return false;

            int x, y;
            if (place == HintPlace.Top)
            {
                x = client.Left + (client.Width - card.Width) / 2;
                y = client.Top + (int)Math.Round(client.Height * TopShare);
            }
            else
            {
                x = client.Left + (int)Math.Round(EdgeDip * scene.Scale);
                if (scene.Dialogue.IsEmpty)
                {
                    y = client.Top + (client.Height - card.Height) / 2;
                }
                else
                {
                    y = scene.Dialogue.Top - (int)Math.Round(AboveDialogueDip * scene.Scale) - card.Height;
                    if (y < client.Top + client.Height * LeftTopLimit) return false;
                }
            }

            var candidate = new Rectangle(x, y, card.Width, card.Height);
            if (!IsClear(scene, candidate)) return false;
            bounds = candidate;
            return true;
        }

        public static bool IsClear(in HintScene scene, Rectangle card)
        {
            if (card.IsEmpty || !scene.Client.Contains(card)) return false;
            int clear = (int)Math.Ceiling(ClearDip * Math.Max(0, scene.Scale));
            Rectangle grown = Rectangle.Inflate(card, clear, clear);
            if (!scene.Dialogue.IsEmpty && grown.IntersectsWith(scene.Dialogue)) return false;
            if (scene.KeepClear != null)
                foreach (Rectangle area in scene.KeepClear)
                    if (!area.IsEmpty && grown.IntersectsWith(area)) return false;
            return true;
        }

        // Reserve the largest possible subtitle panel in pixels so long lines cannot displace a pinned sheet.
        // Outside the game, choose by largest overlap with dialogue, game or app in that order, then use the primary monitor.
        public static Rectangle ScreenOutsideGame(IReadOnlyList<(Rectangle Bounds, Rectangle WorkArea, bool Primary)> screens, params Rectangle[] anchors)
        {
            if (screens == null || screens.Count == 0) return Rectangle.Empty;
            foreach (Rectangle anchor in anchors)
            {
                if (anchor.Width <= 0 || anchor.Height <= 0) continue;
                long best = 0;
                Rectangle work = Rectangle.Empty;
                foreach (var s in screens)
                {
                    Rectangle overlap = Rectangle.Intersect(s.Bounds, anchor);
                    long size = overlap.IsEmpty ? 0 : (long)overlap.Width * overlap.Height;
                    if (size > best) (best, work) = (size, s.WorkArea);
                }
                if (best > 0) return work;
            }
            foreach (var s in screens) if (s.Primary) return s.WorkArea;
            return screens[0].WorkArea;
        }

        public static Rectangle PanelReserve(Rectangle window, bool growsUpward, int maxPanelWidth, int maxPanelHeight)
        {
            if (window.Width <= 0 || window.Height <= 0) return Rectangle.Empty;
            int width = maxPanelWidth > 0 ? Math.Min(window.Width, maxPanelWidth) : window.Width;
            int height = Math.Max(window.Height, maxPanelHeight);
            return new Rectangle(window.Left + (window.Width - width) / 2, growsUpward ? window.Bottom - height : window.Top, width, height);
        }

        // Keep answer choices, active stamina strips and screen anchors clear
        // so the card cannot blind a reader.
        public static List<Rectangle> GameAreas(GameDesktop desktop, Rectangle client, bool staminaReaderOn)
        {
            var areas = new List<Rectangle>(2);
            if (desktop == null) return areas;
            if (AnswerGeometry.TryPlace(desktop.Answers, client, out Rectangle answers, out _)) areas.Add(answers);
            if (!staminaReaderOn) return areas;

            Rectangle strip = StaminaLocator.SearchArea(client, desktop.StaminaScreen);
            if (!strip.IsEmpty) areas.Add(strip);
            if (desktop.Assist?.Screens != null && AssistGeometry.IsChecked(desktop.Assist.Checked, client.Size))
                foreach (GameAssistScreen screen in desktop.Assist.Screens.Values)
                    foreach (GameAssistAnchor anchor in screen?.Anchors ?? Array.Empty<GameAssistAnchor>())
                        if (AssistGeometry.TryPlace(anchor, desktop.Assist.Canvas, client, ScreenProbe.Slack, out Rectangle patch)) areas.Add(patch);
            return areas;
        }
    }
}
