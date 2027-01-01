using System.Drawing;
using System;
using GI_Subtitles.Services.Assist;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Answers
{
    public enum AnswerAvailability
    {
        Available,
        NotForGame,
        NotForShape,
    }

    // Scale canvas pixels from the client corner.
    // Disable answers for missing measurements or unverified window shapes.
    public static class AnswerGeometry
    {
        public static AnswerAvailability Availability(GameAnswers answers, Size client)
        {
            if (!IsUsable(answers)) return AnswerAvailability.NotForGame;
            return AssistGeometry.IsChecked(answers.Checked, client) ? AnswerAvailability.Available : AnswerAvailability.NotForShape;
        }

        private static bool IsUsable(GameAnswers answers) =>
            answers?.Canvas != null && answers.Checked != null && AssistGeometry.FitsCanvas(answers.Box, answers.Canvas)
            && answers.Ink is { Level: > 0 and < 255, LineHeight: > 0 } && answers.PillPad >= 0;

        // Return screen pixels and the scale used for line height and padding.
        public static bool TryPlace(GameAnswers answers, Rectangle client, out Rectangle box, out double scale)
        {
            box = Rectangle.Empty;
            scale = 0;
            if (Availability(answers, client.Size) != AnswerAvailability.Available) return false;
            if (!AssistGeometry.TryPlace(answers.Box, answers.Canvas, client, 0, out box)) return false;
            scale = AssistGeometry.Scale(answers.Canvas, client.Size);
            return true;
        }

        // The dialogue stands at the foot of the area a player marks, however tall the area is.
        public static Rectangle DialogueIn(Rectangle area, GameRegionProfile profile, double gameHeight)
        {
            int height = Math.Min(area.Height, (int)(profile.DialogueHPct * gameHeight));
            return area with { Y = area.Bottom - height, Height = height };
        }

        // Where the game's picture stands in a film, judged by the dialogue and never outside the window that plays it.
        public static Rectangle FilmPicture(Rectangle area, GameRegionProfile profile, Rectangle window)
        {
            double width = area.Width / profile.DialogueWPct, height = width * 9 / 16;
            double x = area.X - profile.DialogueXPct * width, y = DialogueIn(area, profile, height).Y - profile.DialogueYPct * height;
            if (window.IsEmpty) return new((int)x, (int)y, (int)width, (int)height);
            (width, height) = (Math.Min(width, window.Width), Math.Min(height, window.Height));
            return new((int)Math.Clamp(x, window.Left, window.Right - width), (int)Math.Clamp(y, window.Top, window.Bottom - height), (int)width, (int)height);
        }
    }
}
