using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Controls.Primitives;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp.Extensions;
using static GI_Test.RenderTestKit;
using Drawing = System.Drawing;

namespace GI_Test
{
    [TestClass]
    public class GuideScanRenderTests
    {
        [TestMethod]
        public void ABackgroundRefreshCannotExposeTheBrowserOrErrorsUnderThePicker()
        {
            RunSta(() =>
            {
                var page = new CharactersPage { ScanAllowed = () => true };
                page.ScanHost.Content = new GuideScanView { ReadingAllowed = () => true };
                foreach (var state in Enum.GetValues<CharactersPage.PageState>())
                {
                    page.ShowState(state);
                    Assert.AreEqual(Visibility.Collapsed, page.Browser.Visibility);
                    Assert.AreEqual(Visibility.Collapsed, page.EmptyState.Visibility);
                    Assert.AreEqual(Visibility.Collapsed, page.ErrorState.Visibility);
                    Assert.AreEqual(Visibility.Visible, page.ScanHost.Visibility);
                }
                page.ShowState(CharactersPage.PageState.Error);
                page.CloseScan();
                Assert.AreEqual(Visibility.Visible, page.ErrorState.Visibility);
                Assert.AreEqual(Visibility.Collapsed, page.ScanHost.Visibility);
                Assert.AreEqual(Visibility.Collapsed, page.Browser.Visibility);
            });
        }

        [TestMethod]
        public void ReturningToTheCurrentCharacterCancelsAnIntermediateSelection()
        {
            RunSta(() =>
            {
                var page = new CharactersPage { GameSource = () => "Genshin", FetchImages = false };
                foreach (var d in Strings("pl-PL")) page.Resources.MergedDictionaries.Add(d);
                page.ShowShortcut("Alt+Shift+K");
                StringAssert.Contains(page.ShortcutHint.Text, "Alt+Shift+K");
                Assert.IsFalse(page.ShortcutHint.Text.Contains("Ctrl+Q"));
                page.ShowShortcut(null);
                Assert.AreEqual(Visibility.Collapsed, page.ShortcutHint.Visibility);
                var loading = page.LoadAsync("Genshin", _ => System.Threading.Tasks.Task.FromResult(CharacterTeamIndexTests.Roster()));
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while ((!loading.IsCompleted || page.OverviewHost.Content == null) && timer.Elapsed < TimeSpan.FromSeconds(5))
                {
                    DoEvents();
                    System.Threading.Thread.Sleep(5);
                }
                Assert.IsTrue(loading.IsCompletedSuccessfully);
                var before = page.OverviewHost.Content;
                Assert.IsNotNull(before);
                var model = ((CharacterOverviewViewModel)((CharacterOverviewView)before).DataContext).Model;
                var images = new System.Threading.Tasks.TaskCompletionSource<bool>();
                async System.Threading.Tasks.Task WhenHere(CharacterOverviewModel shown) { await images.Task; await page.RedrawAsync(shown, shown); }
                var redraw = WhenHere(model);
                int first = page.CharacterList.SelectedIndex;
                page.CharacterList.SelectedIndex = first == 0 ? 1 : 0;
                var pending = page.PendingSelection;
                Assert.IsFalse(page.OverviewHost.IsEnabled);
                page.CharacterList.SelectedIndex = first;
                Assert.IsTrue(page.OverviewHost.IsEnabled);
                timer.Restart();
                while (!pending.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(5))
                {
                    DoEvents();
                    System.Threading.Thread.Sleep(5);
                }
                Assert.IsTrue(pending.IsCompletedSuccessfully);
                DoEvents();
                Assert.AreSame(before, page.OverviewHost.Content);
                images.SetResult(true);
                timer.Restart();
                while (!redraw.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(5))
                {
                    DoEvents();
                    System.Threading.Thread.Sleep(5);
                }
                Assert.IsTrue(redraw.IsCompletedSuccessfully);
                Assert.AreNotSame(before, page.OverviewHost.Content);
                var refreshed = page.OverviewHost.Content;
                var obsolete = WhenHere(TeamFinderTests.Example());
                Assert.IsTrue(obsolete.IsCompletedSuccessfully);
                Assert.AreSame(refreshed, page.OverviewHost.Content);
            });
        }

        // A keyboard user presses Enter in the list and stands on the page's first button when the guide arrives. Two redraws in a row
        // keep the place the player scrolled to.
        [TestMethod]
        public void ANewGuide_DoesNotWaitForTheKeyboard_AndRedrawsKeepTheFocusAndThePlace()
        {
            RunSta(() =>
            {
                var page = new CharactersPage { GameSource = () => "Genshin", FetchImages = false };
                foreach (var d in Strings("en-US")) page.Resources.MergedDictionaries.Add(d);
                var window = new Window { Content = page, Width = 900, Height = 500, Left = -4000, Top = 0, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
                window.Show();
                try
                {
                    void Until(Func<bool> done)
                    {
                        var timer = System.Diagnostics.Stopwatch.StartNew();
                        while (!done() && timer.Elapsed < TimeSpan.FromSeconds(5)) { DoEvents(); System.Threading.Thread.Sleep(5); }
                    }
                    var loading = page.LoadAsync("Genshin", _ => System.Threading.Tasks.Task.FromResult(CharacterTeamIndexTests.Roster()));
                    Until(() => loading.IsCompleted && page.OverviewHost.Content != null);
                    CharacterOverviewView Shown() => (CharacterOverviewView)page.OverviewHost.Content;
                    var model = ((CharacterOverviewViewModel)Shown().DataContext).Model;

                    var before = Shown();
                    before.ScrollTo(120);
                    Until(() => before.VerticalOffset > 0);
                    double place = before.VerticalOffset;
                    Assert.IsTrue(place > 0);
                    // What the player would see at each frame: never the new page from its top.
                    var frames = new System.Collections.Generic.List<double>();
                    void Look(object sender, EventArgs e) { if (Shown() != before) frames.Add(Shown().VerticalOffset); }
                    CompositionTarget.Rendering += Look;
                    var both = System.Threading.Tasks.Task.WhenAll(page.RedrawAsync(model, model), page.RedrawAsync(model, model));
                    Until(() => both.IsCompleted);
                    Assert.IsTrue(both.IsCompletedSuccessfully);
                    Until(() => frames.Count > 2);
                    CompositionTarget.Rendering -= Look;
                    Assert.AreNotSame(before, Shown());
                    CollectionAssert.AreEqual(new[] { place }, frames.Distinct().ToArray());
                    Assert.AreEqual(place, Shown().VerticalOffset);

                    before = Shown();
                    var button = (FrameworkElement)before.FindName("SitePageButton");
                    if (!button.Focus() || !before.IsKeyboardFocusWithin) Assert.Inconclusive("This session gives the window no keyboard focus.");
                    var images = page.RedrawAsync(model, model);
                    var guide = page.RedrawAsync(model, model, newText: true);
                    Until(() => guide.IsCompleted);
                    Assert.IsTrue(guide.IsCompletedSuccessfully);
                    Assert.AreNotSame(before, Shown());
                    Until(() => ((FrameworkElement)Shown().FindName("SitePageButton")).IsKeyboardFocused);
                    Assert.IsTrue(((FrameworkElement)Shown().FindName("SitePageButton")).IsKeyboardFocused);
                    Until(() => images.IsCompleted);
                    Assert.IsTrue(images.IsCompletedSuccessfully);

                    // The text above grows: what the player reads stays where it is on the screen, and the button they are on keeps the keyboard.
                    double Top(string section) => ((FrameworkElement)Shown().FindName("Section_" + section)).TransformToAncestor(Shown()).Transform(new Point()).Y;
                    before = Shown();
                    before.ScrollToSection("Teams");
                    ((UIElement)before.FindName("MoreOnSiteLink")).Focus();
                    before.ScrollToSection("Teams");
                    before.UpdateLayout();
                    double top = Top("Teams"), offset = before.VerticalOffset;
                    var line = new AiLocalized { En = string.Join(" ", Enumerable.Repeat("A longer verdict.", 60)) };
                    model.BuildGuide = new OverviewBuildGuide { Lead = line, BuildIf = line };
                    guide = page.RedrawAsync(model, model, newText: true);
                    Until(() => guide.IsCompleted && Shown() != before && Shown().VerticalOffset > 0);
                    DoEvents();
                    Assert.IsTrue(Shown().VerticalOffset > offset + 20, "the page above grew");
                    Assert.AreEqual(top, Top("Teams"), 1.5);
                    Assert.IsTrue(((FrameworkElement)Shown().FindName("MoreOnSiteLink")).IsKeyboardFocused);

                    // The same inside one section: the first team's card grows above the line on the screen. The guide waits while the
                    // keyboard is on a button without a twin, and comes as soon as it moves to one that has it.
                    before = Shown();
                    before.ScrollTo(before.VerticalOffset + 250);
                    before.UpdateLayout();
                    var tab = Descendants<ButtonBase>(before).First(b => b.Name.Length == 0 && b.IsVisible && b.Focusable);
                    tab.Focus();
                    model.BuildGuide = new OverviewBuildGuide { Lead = line, BuildIf = line, Ways = new System.Collections.Generic.Dictionary<int, OverviewGuideWay> { [0] = new() { When = line, How = line, Watch = line } } };
                    guide = page.RedrawAsync(model, model, newText: true);
                    for (int i = 0; i < 20; i++) { DoEvents(); System.Threading.Thread.Sleep(5); }
                    Assert.AreSame(before, Shown());
                    before.ScrollTo(offset + 830);
                    before.UpdateLayout();
                    var read = before.Place.Lines[0];
                    top = Top("Teams");
                    ((UIElement)before.FindName("SitePageButton")).Focus();
                    before.ScrollTo(offset + 830);
                    Until(() => guide.IsCompleted && Shown() != before && Shown().VerticalOffset > 0);
                    DoEvents();
                    Assert.AreEqual(read.Top, Shown().Place.Lines.Single(l => l.Text == read.Text).Top, 1.5);
                    Assert.IsTrue(Top("Teams") < top - 20, "the section grew above that line");

                    window.Hide();
                    var seen = page.SeenAsync();
                    DoEvents();
                    Assert.IsFalse(seen.IsCompleted, "a page nobody sees asks for no guide");
                    window.Show();
                    Until(() => seen.IsCompleted);
                    Assert.IsTrue(seen.IsCompletedSuccessfully);
                }
                finally { window.Close(); }
            });
        }

        [TestMethod]
        public void ConsentAndQuestResultsInBothLanguages()
        {
            RunSta(() =>
            {
                foreach (var (culture, tone, width, scale) in new[] {
                    ("pl-PL", "Dark", 740, 2.0), ("en-US", "Light", 580, 1.5) })
                {
                    var catalog = CharacterTeamIndexTests.Roster();
                    var items = catalog.Characters.Select(c => new CharacterListItem { Display = c.Name, Id = c.Id, Initial = c.Name[..1] }).ToArray();
                    // Render with the local cache when supplied. Missing portraits still exercise the initials.
                    string folder = Environment.GetEnvironmentVariable("KAPTION_TEST_CHARACTER_DIR");
                    string roster = Environment.GetEnvironmentVariable("KAPTION_TEST_CHARACTER_ROSTER");
                    if (!string.IsNullOrEmpty(folder) && !string.IsNullOrEmpty(roster))
                    {
                        using var http = new HttpClient();
                        var cache = new CharacterImageCache(Path.Combine(folder, "icons"), http);
                        using var file = JsonDocument.Parse(File.ReadAllText(roster));
                        var images = file.RootElement.GetProperty("characters").EnumerateArray()
                            .ToDictionary(c => c.GetProperty("id").GetString(), c => c.GetProperty("image").GetString());
                        foreach (var item in items)
                            item.IconPath = cache.CachedPathOrNull("https://enka.network/ui/" + Path.GetFileNameWithoutExtension(images[item.Id]) + ".png");
                    }
                    var scan = new GuideScanView { ReadingAllowed = () => true };
                    var host = new Border { Child = scan, Padding = new Thickness(12) };
                    host.SetResourceReference(Border.BackgroundProperty, "BgBrush");
                    foreach (var dictionary in Strings(culture)) host.Resources.MergedDictionaries.Add(dictionary);
                    host.Resources.MergedDictionaries.Add(Dictionary($"Themes/Palette.{tone}.xaml"));
                    host.Resources.MergedDictionaries.Add(Dictionary("Resources/ModernStyles.xaml"));
                    host.Resources.MergedDictionaries.Add(Dictionary($"Resources/CharacterPalette{tone}.xaml"));
                    host.Resources.MergedDictionaries.Add(Dictionary("Resources/CharacterLayoutPage.xaml"));
                    scan.Start(null, catalog, items, () => { });
                    scan.ShowCharacters(items, false);
                    Layout(host, width, 560);
                    var boxes = Descendants<ToggleButton>((ItemsControl)scan.FindName("Choices")).ToArray();
                    Assert.AreEqual(items.Length, boxes.Length);
                    Assert.IsTrue(boxes.All(c => c.IsChecked == false));
                    Assert.IsFalse(((Button)scan.FindName("Confirm")).IsEnabled);
                    boxes[0].IsChecked = true;
                    boxes[0].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.IsTrue(((Button)scan.FindName("Confirm")).IsEnabled);
                    Layout(host, width, 560);
                    Save(Snapshot(host, scale), $"scan-{tone}-names.png");
                    var guides = GuideScanTests.Guides(GuideScanTests.Feed);
                    guides[0] = guides[0] with { MatchedStep = 2 };
                    scan.ShowQuests(guides);
                    Layout(host, width, 560);
                    var links = Descendants<Button>((ItemsControl)scan.FindName("Guides")).ToList();
                    Assert.AreEqual(2, links.Count);
                    StringAssert.EndsWith(links[0].ToolTip.ToString(), "#s2");
                    Assert.IsTrue(links.All(c => c.Focusable && c.IsTabStop));
                    StringAssert.Contains(System.Windows.Automation.AutomationProperties.GetName(links[0]), "2");
                    Assert.IsFalse(System.Windows.Automation.AutomationProperties.GetName(links[1]).Contains("2"));
                    Assert.IsTrue(links.All(c => c.ToolTip.ToString().StartsWith("https://kaption.one/", StringComparison.Ordinal)));
                    Save(Snapshot(host, scale), $"scan-{tone}-quests.png");
                    scan.ShowWatchResults(GuideScanTests.Guides(GuideScanTests.Feed), interrupted: true);
                    Layout(host, width, 560);
                    Assert.AreEqual(2, scan.Guides.Items.Count);
                    StringAssert.StartsWith(scan.Status.Text, (string)host.FindResource("Scan_WatchInterrupted"));
                    Save(Snapshot(host, scale), $"scan-{tone}-interrupted.png");
                    scan.ShowWatchResults([], interrupted: true);
                    Assert.AreEqual((string)host.FindResource("Scan_WatchUnavailable"), scan.Status.Text);
                    Assert.AreEqual(0, scan.Guides.Items.Count);
                    string feed = Environment.GetEnvironmentVariable("KAPTION_TEST_QUEST_FEED");
                    if (!string.IsNullOrEmpty(feed))
                    {
                        var all = GuideScanTests.Guides(File.ReadAllText(feed));
                        var titles = all.GroupBy(q => q.Primogems.HasValue)
                            .Select(g => g.FirstOrDefault(q => q.TitlePl != null)?.TitlePl ?? g.First().Title);
                        var matches = GuideScan.Quests(all, titles);
                        Assert.IsTrue(matches.Count > 0);
                        scan.ShowQuests(matches);
                        Layout(host, width, 500);
                        Save(Snapshot(host, scale), $"scan-{tone}-public.png");
                    }
                }
            });
        }

        [TestMethod]
        public void ProcessorRecognizesCatalogNamesAndObjectivesFromRenderedLabels()
        {
            using var image = new Drawing.Bitmap(1920, 1080);
            using (var graphics = Drawing.Graphics.FromImage(image))
            using (var font = new Drawing.Font("Segoe UI", 30, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel))
            {
                graphics.Clear(Drawing.Color.FromArgb(29, 42, 63));
                graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                graphics.DrawString("Columbina", font, Drawing.Brushes.White, 100, 145);
                graphics.DrawString("Nahida", font, Drawing.Brushes.White, 550, 145);
                graphics.DrawString("Go to Amakane Island", font, Drawing.Brushes.Gold, 100, 530);
            }
            using var frame = image.ToMat();
            using var reader = StaminaTestKit.ProcessorEngine();
            var lines = reader.DetectTextFromMat(frame).TextBlocks.Where(b => b.Score >= .65f).Select(b => b.Text).ToArray();
            Assert.AreEqual(2, GuideScan.Characters(CharacterTeamIndexTests.Roster().Characters, lines).Count);
            Assert.AreEqual(1, GuideScan.Quests(GuideScanTests.Guides(GuideScanTests.Feed), lines).Count);
        }
    }
}
