using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Views
{
    // Mark beta games in both pickers so players know subtitles may be unavailable.
    internal static class GamePickerContent
    {
        internal static string BetaWord => Application.Current?.TryFindResource("Game_BetaBadge") as string ?? "Beta";

        internal static object For(GameRegionProfile game)
        {
            if (!GameRegistry.IsBeta(game.GameId)) return game.DisplayName;
            var word = new TextBlock { Text = BetaWord, FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            word.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextBrush");
            var badge = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(0, 1, 0, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = word,
            };
            badge.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
            var panel = new WrapPanel(); // the badge goes below a name that fills the tile
            panel.Children.Add(new TextBlock { Text = game.DisplayName, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(badge);
            return panel;
        }

        // Include beta status in the screen reader name.
        internal static void Apply(ContentControl picker, GameRegionProfile game)
        {
            picker.Content = For(game);
            AutomationProperties.SetName(picker, GameRegistry.IsBeta(game.GameId) ? $"{game.DisplayName}, {BetaWord}" : game.DisplayName);
        }
    }
}
