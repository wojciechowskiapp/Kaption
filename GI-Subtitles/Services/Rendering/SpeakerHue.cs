using System;
using System.Windows.Media;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Views;

namespace GI_Subtitles.Services.Rendering
{
    // Use the element hue only for known speakers.
    // Keep the tag neutral without loading data on the display path.
    public static class SpeakerHue
    {
        public static Color? For(string gameTag, string speaker)
        {
            try
            {
                var (character, game) = SpeakerCharacter.Find(gameTag, speaker);
                return string.IsNullOrWhiteSpace(character?.Element) ? null : ElementPalette.For(game, character.Element);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
