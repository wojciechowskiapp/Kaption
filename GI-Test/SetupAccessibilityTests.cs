using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test;

[TestClass]
public class SetupAccessibilityTests
{
    [TestMethod]
    [DataRow("pl-PL")]
    [DataRow("en-US")]
    public void LargeTextKeepsTheGameInstructionsAndWarningWithinReach(string language)
    {
        RunSta(() =>
        {
            var game = GameRegistry.Current.Listed.First(g => GameRegistry.ShowsDisplayModeTip(g.GameId));
            var host = LoadLooseWindow("Views/OnboardingWindow.xaml", language, out var window, "Dark");
            OnboardingTests.Fill(host, window, OnboardingStep.Game, language, game.GameId, gameRunning: false);
            // 1366 × 768, 125% display scaling and a taskbar. ShellWindow scales the whole content.
            ((FrameworkElement)host.Child).LayoutTransform = new ScaleTransform(2, 2);
            Layout(host, 1092, 566);
            var scroll = (ScrollViewer)window.FindName("StepScroller");
            var warning = (FrameworkElement)window.FindName("DisplayModeNotice");
            var description = (FrameworkElement)window.FindName("RegionStatus");
            var preview = (FrameworkElement)window.FindName("RegionCard");
            Assert.IsTrue(scroll.ScrollableHeight < 3 * scroll.ViewportHeight, "The tip is many screens below the game.");
            SaveReview(Snapshot(host, 1.25), $"setup/game-large-{language}.png");

            foreach (var item in new[] { preview, warning })
            {
                item.BringIntoView();
                Layout(host, 1092, 566);
                var target = item == preview ? description : warning;
                var bounds = target.TransformToAncestor(scroll).TransformBounds(new Rect(target.RenderSize));
                Assert.IsTrue(bounds.Width > 0 && bounds.Height > 0 && bounds.Left >= -1 && bounds.Top >= -1
                    && bounds.Right <= scroll.ViewportWidth + 1 && bounds.Bottom <= scroll.ViewportHeight + 1,
                    $"{target.Name} at {bounds} outside {scroll.ViewportWidth} × {scroll.ViewportHeight}");
                string view = item == preview ? "frame" : "display-mode";
                SaveReview(Snapshot(host, 1.25), $"setup/{view}-large-{language}.png");
            }
        });
    }
}
