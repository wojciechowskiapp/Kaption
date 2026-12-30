using System.Drawing;
using GI_Subtitles.Services.Assist;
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
    }
}
