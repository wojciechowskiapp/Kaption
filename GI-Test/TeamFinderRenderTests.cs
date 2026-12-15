using System.Linq;
using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.CharacterTeamIndexTests;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    [TestClass]
    public class TeamFinderRenderTests
    {
        [TestMethod]
        public void ExpandedResultsSurviveRedrawAndRosterRefresh()
        {
            RunSta(() =>
            {
                var model = TeamFinderTests.Example();
                model.Teams = model.Teams.Concat(model.Teams).ToArray();
                TeamFinderView Make() => new() { DataContext = new CharacterOverviewViewModel(model) };
                var finder = Make();
                finder.Expand.IsChecked = true;
                finder.Apply([Columbina]);
                Assert.AreEqual(3, finder.Matches.Items.Count);
                finder.More.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                var redraw = Make();
                redraw.RestoreFrom(finder);
                Assert.AreEqual(4, redraw.Matches.Items.Count);
                redraw.Apply([Columbina, Lauma]);
                Assert.AreEqual(4, redraw.Matches.Items.Count);
            });
        }

        [TestMethod]
        public void RedrawWaitsForPreviousSaveAndReadOnlyRefreshKeepsTheFailureVisible()
        {
            RunSta(() =>
            {
                var model = TeamFinderTests.Example();
                model.Game = "finder" + Guid.NewGuid().ToString("N");
                TeamFinderView Make() => new() { DataContext = new CharacterOverviewViewModel(model) };
                var first = Make();
                first.Expand.IsChecked = true;
                first.Apply([]);
                using var gate = new System.Threading.ManualResetEventSlim();
                using var entered = new System.Threading.ManualResetEventSlim();
                first.Refresh(() =>
                {
                    entered.Set();
                    return gate.Wait(TimeSpan.FromSeconds(5)) && OwnedRoster.AddRange(model.Game, [Columbina]);
                });
                Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(3)));
                var other = TeamFinderTests.Example();
                other.Game = model.Game;
                other.CharacterId = Flins;
                var different = new TeamFinderView { DataContext = new CharacterOverviewViewModel(other) };
                different.RestoreFrom(first);
                Assert.AreSame(first.PendingWrite, different.PendingWrite);
                Assert.IsFalse(different.Expand.IsChecked == true);
                Assert.AreEqual(0, different.Matches.Items.Count);
                var redraw = Make();
                redraw.RestoreFrom(first);
                Assert.IsFalse(first.PendingWrite.IsCompleted);
                Assert.AreSame(first.PendingWrite, redraw.PendingWrite);
                redraw.DataContext = null;
                redraw.DataContext = new CharacterOverviewViewModel(model);
                Assert.AreSame(first.PendingWrite, redraw.PendingWrite);
                bool sawEarlierPick = false;
                redraw.Refresh(() =>
                {
                    sawEarlierPick = OwnedRoster.ForGame(model.Game).Contains(Columbina);
                    return false;
                });
                gate.Set();
                void WaitForSave()
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    while ((redraw.IsRefreshing || first.IsRefreshing) && watch.Elapsed < TimeSpan.FromSeconds(5))
                    {
                        DoEvents();
                        System.Threading.Thread.Sleep(5);
                    }
                    Assert.IsFalse(redraw.IsRefreshing || first.IsRefreshing);
                }
                WaitForSave();
                Assert.IsTrue(sawEarlierPick);
                redraw.Refresh();
                WaitForSave();
                Assert.AreEqual(Visibility.Visible, redraw.Error.Visibility);
                redraw.Refresh(() => OwnedRoster.Remove(model.Game, Columbina));
                WaitForSave();
                Assert.AreEqual(Visibility.Collapsed, redraw.Error.Visibility);
            });
        }

        [TestMethod]
        public void Finder_OnlySavesExplicitPicksAndClearsTheCurrentGuide()
        {
            RunSta(() =>
            {
                var model = TeamFinderTests.Example();
                model.Game = "finder" + Guid.NewGuid().ToString("N");
                Assert.IsTrue(OwnedRoster.AddRange(model.Game, new[] { "other" }));
                var finder = new TeamFinderView { DataContext = new CharacterOverviewViewModel(model) };
                var panel = (Border)finder.FindName("Panel");
                var options = (ItemsControl)finder.FindName("Choices");
                void WaitForSave()
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    while (finder.IsRefreshing && watch.Elapsed < TimeSpan.FromSeconds(5))
                    {
                        DoEvents();
                        System.Threading.Thread.Sleep(5);
                    }
                    Assert.IsFalse(finder.IsRefreshing);
                    Layout(finder, 650);
                }
                void Click(ButtonBase button)
                {
                    button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    WaitForSave();
                }
                var expand = (ToggleButton)finder.FindName("Expand");
                expand.IsChecked = true;
                Click(expand);
                var chips = Descendants<ToggleButton>(options).ToArray();
                Assert.IsTrue(chips.All(c => c.IsChecked == false));
                chips.First().RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                chips.Last().RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                WaitForSave();
                Assert.AreEqual(3, OwnedRoster.ForGame(model.Game).Count);
                Click(chips.Last());
                Click(chips.First());
                Click(chips.First());
                Assert.IsTrue(OwnedRoster.ForGame(model.Game).Contains(Columbina));
                Assert.IsTrue(chips.First().IsChecked == true);
                Click(chips.First());
                Assert.IsFalse(OwnedRoster.ForGame(model.Game).Contains(Columbina));
                Click(chips.Last());
                Click((Button)finder.FindName("Clear"));
                Assert.AreEqual(2, OwnedRoster.ForGame(model.Game).Count);
                Click((Button)finder.FindName("Confirm"));
                Assert.AreEqual("other", OwnedRoster.ForGame(model.Game).Single());
            });
        }

        [TestMethod]
        public void Finder_ShowsRealSlotsAndJumpsToTheOriginalCard()
        {
            RunSta(() =>
            {
                foreach (var (culture, tone, width, scale) in new[] {
                    ("pl-PL", "Dark", 820, 1.0), ("en-US", "Light", 420, 1.5) })
                {
                    var model = TeamFinderTests.Example();
                    var view = new CharacterOverviewView(model);
                    var host = new Border { Child = view, Background = tone == "Dark" ? Brushes.Black : Brushes.White };
                    foreach (var dictionary in Strings(culture)) host.Resources.MergedDictionaries.Add(dictionary);
                    host.Resources.MergedDictionaries.Add(Dictionary($"Themes/Palette.{tone}.xaml"));
                    host.Resources.MergedDictionaries.Add(Dictionary($"Resources/CharacterPalette{tone}.xaml"));
                    host.Resources.MergedDictionaries.Add(Dictionary("Resources/CharacterLayoutPage.xaml"));
                    Layout(host, width, 830);
                    var finder = (TeamFinderView)view.FindName("Finder");
                    var panel = (Border)finder.FindName("Panel");
                    Assert.AreEqual(Visibility.Collapsed, panel.Visibility);
                    finder.Visibility = Visibility.Collapsed;
                    Layout(host, width);
                    Assert.IsTrue(view.ScrollToSection("Teams"));
                    Layout(host, width);
                    Save(Snapshot(host, scale), $"finder-{tone}-before.png");
                    finder.Visibility = Visibility.Visible;
                    panel.Visibility = Visibility.Visible;
                    ((ToggleButton)finder.FindName("Expand")).IsChecked = true;
                    finder.Apply(new[] { Columbina, Flins, Ineffa, Sucrose, Nefer });
                    Layout(host, width);
                    view.ScrollToSection("Teams");
                    Layout(host, width);
                    var chips = Descendants<ToggleButton>((ItemsControl)finder.FindName("Choices")).ToList();
                    Assert.AreEqual(7, chips.Count);
                    Assert.AreEqual(5, chips.Count(c => c.IsChecked == true));
                    Assert.IsTrue(chips.All(c => c.ActualWidth <= panel.ActualWidth));
                    var teams = Descendants<Button>((ItemsControl)finder.FindName("Matches")).ToList();
                    Assert.AreEqual(2, teams.Count);
                    StringAssert.Contains(AutomationProperties.GetName(teams[0]), "4 / 4");
                    StringAssert.Contains(AutomationProperties.GetName(teams[0]), (string)host.FindResource("Char_Finder_Complete"));
                    StringAssert.Contains(AutomationProperties.GetName(teams[1]), (string)host.FindResource("Char_Finder_Missing"));
                    StringAssert.Contains(AutomationProperties.GetName(teams[1]), "Lauma, Nahida");
                    Save(Snapshot(host, scale), $"finder-{tone}-after.png");
                    int requested = -1;
                    finder.TeamRequested += i => requested = i;
                    teams[0].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.AreEqual(1, requested);
                    var cards = (ItemsControl)view.FindName("TeamCards");
                    var target = Descendants<Border>(cards.ItemContainerGenerator.ContainerFromIndex(1)).First();
                    Assert.IsTrue(target.Focusable, "the jump target accepts keyboard focus on the character page");
                    Assert.AreEqual(model.Teams[1].Name, AutomationProperties.GetName(target));
                    var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(target);
                    Assert.AreEqual(model.Teams[1].Name, peer?.GetName());
                    var redraw = new CharacterOverviewView(model);
                    redraw.Finder.RestoreFrom(finder);
                    Assert.IsTrue(redraw.Finder.Expand.IsChecked == true);
                    Assert.AreEqual(2, redraw.Finder.Matches.Items.Count);
                    var other = TeamFinderTests.Example();
                    other.CharacterId = Flins;
                    var switched = new CharacterOverviewView(other);
                    switched.Finder.RestoreFrom(finder);
                    Assert.IsFalse(switched.Finder.Expand.IsChecked == true);
                    finder.Apply(System.Array.Empty<string>());
                    Assert.AreEqual(0, ((ItemsControl)finder.FindName("Matches")).Items.Count);
                }
            });
        }
    }
}
