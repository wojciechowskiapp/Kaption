using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Today;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.CharacterTeamIndexTests;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    [TestClass]
    public class EndgameTests
    {
        private static readonly EndgameText Tip = new("One", "Jeden");
        private static readonly EndgameBoss Wave = new("Wavebinder", ["electro"], ["bennett"], [Tip]);
        private static readonly EndgameBoss NoRule = new("Emperor of Fire and Iron", [], [], []);
        private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeMilliseconds(1794362400000);
        private const string Stygian = "stygian-onslaught", Theater = "imaginarium-theater", Abyss = "spiral-abyss";
        private const string Hub = "genshin-impact";
        private static EndgameMode Mode(string slug = Stygian)
        {
            string path = "/endgame/genshin-impact/" + slug + "/";
            return new(slug, slug, "Season", Start.ToUnixTimeMilliseconds(), Start.AddDays(10).ToUnixTimeMilliseconds(),
                false, 450, null, new(path, "/pl" + path), [Tip], slug == Stygian ? [Wave, NoRule] : [],
                [], [], [], slug == Abyss ? ["Superconduct"] : []);
        }

        private static CharacterCatalog Lineups()
        {
            string[] first = [Flins, Ineffa, Sucrose, Bennett];
            string[] second = [Flins, Ineffa, Sucrose, Nahida];
            var catalog = Catalog(
                Record(Flins, "Flins", null, null, Team("First", "Pierwsza", "official", first),
                    Team("Other", "Druga", "ai", second), Team("Incomplete", "", "ai", [Flins, Sucrose, Nahida, "unknown"]),
                    Team("Short", "", "ai", [Flins, Ineffa, Sucrose])),
                Record(Ineffa, "Ineffa", null, null, Team("Same", "", "ai", first.Reverse().ToArray())),
                Record(Sucrose, "Sucrose", null, null), Record(Bennett, "Bennett", null, null),
                Record(Nahida, "Nahida", null, null));
            catalog.Find(Bennett).Element = "Pyro";
            catalog.Find(Sucrose).Element = "Anemo";
            catalog.Find(Nahida).Element = "Dendro";
            return catalog;
        }

        [TestMethod]
        public void StrictPublicContractAndBoundedRead()
        {
            string Json(EndgameMode m) => JsonSerializer.Serialize(new { schema = 1, modes = new[] { m } }, JsonSerializerOptions.Web);
            EndgameMode[] Parse(string s) => EndgameData.Parse(Encoding.UTF8.GetBytes(s), Hub);
            string valid = Json(Mode());
            Assert.AreEqual("Jeden", Parse(valid).Single().Tips[0].Pick(true));
            Assert.AreEqual(0, Parse("""{"schema":1,"modes":[]}""").Length);
            // The guide links must sit under the asked game's own hub (its manifest's site.hub).
            Assert.IsNull(EndgameData.Parse(Encoding.UTF8.GetBytes(valid), "honkai-star-rail"));
            Assert.IsNull(EndgameData.Parse(Encoding.UTF8.GetBytes(valid), null));
            foreach (var bad in new[] {
                "{", "{}", """{"schema":1,"modes":[null]}""", valid.Replace("\"schema\":1", "\"schema\":2"),
                valid.Replace("\"teams\":null,", ""), valid.Replace("\"endDerived\":false,", ""),
                valid.Replace("/pl/endgame/", "//example.com/"), Json(Mode("unreviewed")),
                Json(Mode() with { EndMs = long.MaxValue }), Json(Mode() with { StartMs = Mode().EndMs }),
                Json(Mode() with { Bosses = [null] }), Json(Mode() with { Guests = [null] }),
                Json(Mode() with { Tips = [new(null, "polski")] }), Json(Mode() with { Elements = ["unknown"] }),
                Json(Mode() with { Reactions = ["other"] }), Json(Mode() with { Href = null }),
                JsonSerializer.Serialize(new { schema = 1, modes = new[] { Mode(), Mode() } }, JsonSerializerOptions.Web),
            }) Assert.IsNull(Parse(bad), bad);
        }

        [TestMethod]
        public async Task OversizedStreamCannotBecomeASeason()
        {
            using var stream = new MemoryStream(new byte[512 * 1024]);
            Assert.IsNull(await EndgameData.ReadAsync(stream, Hub, CancellationToken.None));
            Assert.IsTrue(stream.Position < stream.Length);
        }

        [TestMethod]
        public void BothInstantsShiftFromAsiaWithAnInclusiveEnd()
        {
            foreach (int offset in new[] { 8, 1, -5 })
            {
                var period = Mode().Period(offset);
                Assert.AreEqual(Start.AddHours(8 - offset), period.Start);
                Assert.AreEqual(Start.ToOffset(TimeSpan.FromHours(8)).DateTime, period.Start.DateTime);
                Assert.AreEqual(SeasonPhase.Upcoming, period.At(period.Start.AddMilliseconds(-1)));
                Assert.AreEqual(SeasonPhase.Active, period.At(period.Start));
                Assert.AreEqual(SeasonPhase.Active, period.At(period.End));
                Assert.AreEqual(SeasonPhase.Ended, period.At(period.End.AddMilliseconds(1)));
            }
        }

        [TestMethod]
        public void GuideOrderMissingSlotsAndBossesStayIndependent()
        {
            var c = Lineups();
            var teams = EndgameTeams.Find(Mode(), Wave, c, [Flins, Ineffa, Sucrose, Nahida], "pl-PL");
            Assert.AreEqual(2, teams.Count);
            Assert.AreEqual(1, teams[0].Index);
            Assert.AreEqual("Druga", teams[0].Name);
            Assert.AreEqual(4, teams[0].Owned, "a suggested healer is optional");
            Assert.AreEqual(Flins, teams[0].HostId);
            Assert.AreEqual("Bennett", teams[1].Missing);
            Assert.AreEqual("First", EndgameTeams.Find(Mode(), Wave, c, [Flins], "en-US")[0].Name);
            Assert.AreEqual(0, EndgameTeams.Find(Mode(), NoRule, c, [Flins], "en-US").Count);
            Assert.AreEqual(0, EndgameTeams.Find(Mode(), null, c, [Flins], "en-US").Count);
            var unsorted = EndgameTeams.Find(Mode(), Wave, c, [], "en-US");
            CollectionAssert.AreEqual(new[] { "First", "Other" }, unsorted.Select(t => t.Name).ToArray());
            Assert.IsTrue(unsorted.All(t => t.Owned == 0 && t.HostId == Flins));
            Assert.AreEqual("Flins, Ineffa, Sucrose, Bennett", unsorted[0].Missing);
            Assert.AreEqual(0, EndgameTeams.Find(Mode(), NoRule, c, [], "en-US").Count);
            Assert.AreEqual(0, EndgameTeams.Find(Mode(), Wave, c, ["not-a-member"], "en-US").Count);
        }

        [TestMethod]
        public void TheaterChecksEachMemberAndAbyssNeedsAnExplicitReactionAndBothElements()
        {
            var c = Lineups();
            c.Find(Sucrose).Slug = "guest-slug";
            var theater = Mode(Theater) with { Elements = ["electro"], Guests = ["guest-slug"], Opening = ["bennett"] };
            Assert.AreEqual("First", EndgameTeams.Find(theater, null, c, [Flins], "en").Single().Name);
            Assert.AreEqual(0, EndgameTeams.Find(theater with { Guests = [] }, null, c, [Flins], "en").Count);
            Assert.AreEqual(0, EndgameTeams.Find(Mode(Abyss), null, c, [Flins], "en").Count);
            c.Find(Bennett).Element = "Cryo";
            Assert.AreEqual("First", EndgameTeams.Find(Mode(Abyss), null, c, [Flins], "en").Single().Name);
            Assert.AreEqual(0, EndgameTeams.Find(Mode(Abyss) with { Reactions = [] }, null, c, [Flins], "en").Count);
            c.Find(Flins).Element = c.Find(Ineffa).Element = "Geo";
            Assert.AreEqual(0, EndgameTeams.Find(Mode(Abyss), null, c, [Flins], "en").Count);
        }

        private static void Pump(Task task)
        {
            CharacterOverviewRenderTests.Pump(() => task.IsCompleted);
            Assert.IsTrue(task.IsCompletedSuccessfully, task.Exception?.ToString());
        }

        private static Border Host(FrameworkElement view, string language, string tone)
        {
            var host = new Border { Padding = new Thickness(14) };
            foreach (var d in Strings(language)) host.Resources.MergedDictionaries.Add(d);
            host.Resources.MergedDictionaries.Add(Dictionary($"Themes/Palette.{tone}.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary("Resources/ModernStyles.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary("Themes/Tokens.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary("Themes/Shell.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary($"Resources/CharacterPalette{tone}.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary("Resources/CharacterLayoutPage.xaml"));
            host.SetResourceReference(Border.BackgroundProperty, "BgBrush");
            host.Child = view;
            return host;
        }

        private static CharacterListItem[] Items(CharacterCatalog catalog) => catalog.Characters.Select(c =>
            new CharacterListItem { Id = c.Id, Display = c.Name, Name = c.Name, Initial = c.Name[..1] }).ToArray();

        [TestMethod]
        public void RenderBothPalettesFilterOpenAndWakeAfterEnd()
        {
            RunSta(() =>
            {
                foreach (var (language, tone, width) in new[] { ("pl-PL", "Light", 640), ("en-US", "Dark", 880) })
                {
                    var c = Lineups();
                    var items = Items(c);
                    var now = Start.AddDays(1);
                    var v = new EndgameView
                    {
                        GetLanguage = () => language, Now = () => now, ReadRoster = () => [Flins],
                        Fetch = _ => Task.FromResult(new[] { Mode(), Mode(Abyss) }),
                    };
                    var host = Host(v, language, tone);
                    v.Bind(c, items, items.Single(i => i.Id == Bennett));
                    v.Start();
                    try
                    {
                        Pump(v.PendingTeams);
                        Layout(host, width, 720);
                        Assert.AreEqual(2, v.Matches.Items.Count);
                        Assert.AreEqual(Visibility.Visible, v.Filter.Visibility);
                        Assert.AreEqual(language == "pl-PL" ? "Jeden" : "One", v.Tips.Items[0]);
                        v.Filter.IsChecked = true;
                        v.Filter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        Layout(host, width, 720);
                        var row = (EndgameRow)v.Matches.Items.Cast<object>().Single();
                        Assert.AreSame(items.Single(i => i.Id == Flins), row.Members[0]);
                        var button = Descendants<Button>(v.Matches).Single();
                        Assert.IsTrue(button.Focusable);
                        StringAssert.Contains(AutomationProperties.GetName(button), "1 / 4");
                        EndgameTeam opened = null;
                        v.Leave += team => opened = team;
                        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        Assert.AreSame(row.Team, opened);
                        v.Bosses.SelectedIndex = 1;
                        Assert.AreEqual(0, v.Matches.Items.Count);
                        Assert.AreEqual(v.FindResource("Endgame_NoRule"), v.Summary.Text);
                        v.Bosses.SelectedIndex = 0;
                        Pump(v.PendingTeams);
                        now = Start.AddDays(20);
                        v.Tick();
                        Assert.AreEqual(0, v.Matches.Items.Count);
                        Assert.AreEqual(v.FindResource("Endgame_Closed"), v.Summary.Text);
                    }
                    finally { v.Stop(); }
                }
            });
        }

        [TestMethod]
        public void MountedPageLeavesEndgameForCharacterAndOpensTheExactTeamOnAnotherHost()
        {
            RunSta(() =>
            {
                var catalog = Lineups();
                // Mount without the Genshin farm block (no account settings or network).
                var page = new CharactersPage { GameSource = () => "StarRail", FetchImages = false, PackReady = () => true };
                Pump(page.LoadAsync("StarRail", _ => Task.FromResult(CharacterCatalog.Empty)));
                var window = new Window
                {
                    ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None,
                    Width = 1100, Height = 680, Left = -16000, Top = -16000, Opacity = 0,
                    Content = Host(page, "en-US", "Dark"),
                };
                EndgameView Open()
                {
                    page.EndgameButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    var panel = (EndgameView)page.EndgameHost.Content;
                    panel.Now = () => Start.AddDays(1);
                    panel.Fetch = _ => Task.FromResult(new[] { Mode() });
                    panel.ReadRoster = () => [Flins];
                    panel.Start();
                    Pump(panel.PendingTeams);
                    window.UpdateLayout();
                    return panel;
                }
                try
                {
                    window.Show();
                    page.GameSource = () => "Genshin";
                    Pump(page.LoadAsync("Genshin", _ => Task.FromResult(catalog)));
                    Pump(page.PendingSelection);
                    Open();
                    Assert.IsFalse(page.OpenCharacter("not-found"));
                    Assert.IsTrue(page.EndgameHost.IsVisible);
                    Assert.IsTrue(page.OpenCharacter(Nahida));
                    Pump(page.PendingSelection);
                    Assert.IsNull(page.EndgameHost.Content);
                    Assert.IsTrue(page.Browser.IsVisible);
                    Assert.AreEqual(Nahida, ((CharacterListItem)page.CharacterList.SelectedItem).Id);
                    var panel = Open();
                    var button = Descendants<Button>(panel.Matches).Single(b =>
                        b.DataContext is EndgameRow row && row.Team.HostId == Flins && row.Team.Index == 1);
                    button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Pump(page.PendingSelection);
                    Layout(window.Content as Border, 1100, 680);
                    Assert.IsNull(page.EndgameHost.Content);
                    Assert.AreEqual(Flins, ((CharacterListItem)page.CharacterList.SelectedItem).Id);
                    var view = (CharacterOverviewView)page.OverviewHost.Content;
                    Assert.IsTrue(view.IsVisible);
                    var cards = Descendants<TeamCardBorder>(view.TeamCards).ToArray();
                    Assert.IsTrue(cards.Length >= 2);
                    Assert.AreSame(view.FindResource("Char_Accent"), cards[1].BorderBrush);
                    Assert.AreNotSame(cards[0].BorderBrush, cards[1].BorderBrush);
                    double top = cards[1].TransformToAncestor(view.Scroller).Transform(new Point()).Y;
                    Assert.IsTrue(top >= 0 && top < view.Scroller.ActualHeight, $"Second team at {top}");
                }
                finally { window.Close(); }
            });
        }

        [TestMethod]
        public void ACharacterPageThatCannotBeBuilt_SaysSo_AndTryAgainOpensIt()
        {
            RunSta(() =>
            {
                var page = new CharactersPage { GameSource = () => "Genshin", FetchImages = false, PackReady = () => true };
                Pump(page.LoadAsync("Genshin", _ => Task.FromResult(Lineups())));
                Pump(page.PendingSelection);
                var build = page.BuildPage;
                page.BuildPage = (_, _, _) => throw new InvalidOperationException("broken");
                Assert.IsTrue(page.OpenCharacter(Nahida));
                Pump(page.PendingSelection);
                Assert.AreEqual(Visibility.Visible, page.DetailError.Visibility);
                Assert.AreEqual(Visibility.Collapsed, page.DetailSkeleton.Visibility);

                page.BuildPage = build;
                page.DetailError.Action.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Pump(page.PendingSelection);
                Assert.AreEqual(Visibility.Collapsed, page.DetailError.Visibility);
                Assert.IsTrue(page.OverviewHost.IsEnabled && page.OverviewHost.Content is CharacterOverviewView);
            });
        }

        [TestMethod]
        public void CharactersPageKeepsSelectionAndClosesOnCatalogLoss()
        {
            RunSta(() =>
            {
                var catalog = Lineups();
                var page = new CharactersPage { GameSource = () => "Genshin", FetchImages = false, PackReady = () => true };
                Pump(page.LoadAsync("Genshin", _ => Task.FromResult(catalog)));
                Assert.AreEqual(Visibility.Visible, page.EndgameButton.Visibility);
                Assert.IsTrue(page.OpenCharacter(Flins));
                var selected = page.CharacterList.SelectedItem;
                page.EndgameButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                var panel = (EndgameView)page.EndgameHost.Content;
                Assert.AreEqual(Visibility.Collapsed, page.Browser.Visibility);
                Assert.AreEqual(Visibility.Visible, page.EndgameHost.Visibility);
                panel.Back.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.AreEqual(Visibility.Visible, page.Browser.Visibility);
                Assert.AreSame(selected, page.CharacterList.SelectedItem);
                page.EndgameButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Pump(page.LoadAsync("Genshin", _ => Task.FromResult(CharacterCatalog.Empty)));
                Assert.IsNull(page.EndgameHost.Content);
                Assert.AreEqual(Visibility.Collapsed, page.EndgameButton.Visibility);
            });
        }

        [TestMethod]
        public void FarmCardUidLinkClosesTheEndgamePanelFirst()
        {
            RunSta(() =>
            {
                var page = new CharactersPage { GameSource = () => "Genshin", FetchImages = false, PackReady = () => true };
                Pump(page.LoadAsync("Genshin", _ => Task.FromResult(Lineups())));
                page.EndgameButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.IsNotNull(page.EndgameHost.Content);
                Assert.AreEqual(Visibility.Collapsed, page.FarmHost.Visibility, "the panel covers the farm block");
                page.OpenFarmSettings(focusUid: false);
                Assert.IsNull(page.EndgameHost.Content);
                Assert.AreEqual(Visibility.Visible, page.FarmHost.Visibility);
                Assert.AreEqual(Visibility.Visible, page.Browser.Visibility);
                Assert.IsTrue(page.FarmBlock.SettingsToggle.IsChecked == true);
            });
        }

        [TestMethod]
        public void RefreshKeepsFilterExpandedTeamsAndReadingPosition()
        {
            RunSta(() =>
            {
                string[] partners = [Bennett, Xiangling, Nahida, Nefer, Lauma, Columbina];
                var catalog = Catalog([Record(Flins, "Flins", null, null, partners.Select(id =>
                    Team("Team " + id, "", "official", [Flins, Ineffa, Sucrose, id])).ToArray()),
                    Record(Ineffa, "Ineffa", null, null), Record(Sucrose, "Sucrose", null, null),
                    .. partners.Select(id => Record(id, "Partner " + id, null, null))]);
                var now = Start.AddDays(1);
                var items = Items(catalog);
                var v = new EndgameView
                {
                    Now = () => now, ReadRoster = () => [Flins],
                    Fetch = _ => Task.FromResult(new[] { Mode() }),
                };
                var host = Host(v, "en-US", "Dark");
                v.Bind(catalog, items, items.Single(i => i.Id == Flins));
                v.Start();
                try
                {
                    Pump(v.PendingTeams);
                    Layout(host, 690, 480);
                    v.Filter.IsChecked = true;
                    v.Filter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    v.More.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Layout(host, 690, 480);
                    Assert.AreEqual(6, v.Matches.Items.Count);
                    v.Scroll.ScrollToVerticalOffset(240);
                    Layout(host, 690, 480);
                    double previous = v.Scroll.VerticalOffset;
                    Assert.IsTrue(previous > 0);
                    now = now.AddHours(1);
                    v.Tick();
                    Pump(v.PendingTeams);
                    Layout(host, 690, 480);
                    Assert.IsTrue(v.Filter.IsChecked == true);
                    Assert.AreEqual(6, v.Matches.Items.Count);
                    Assert.AreEqual(previous, v.Scroll.VerticalOffset, 1);
                }
                finally { v.Stop(); }
            });
        }

        [TestMethod]
        public void CatalogRebindNeverLeavesTheOldRowsClickable()
        {
            RunSta(() =>
            {
                var c = Lineups();
                var v = new EndgameView
                {
                    GetLanguage = () => "en-US", Now = () => Start.AddDays(1), ReadRoster = () => [Flins],
                    Fetch = _ => Task.FromResult(new[] { Mode() }),
                };
                var host = Host(v, "en-US", "Dark");
                v.Bind(c, Items(c), null);
                v.Start();
                try
                {
                    Pump(v.PendingTeams);
                    Assert.AreEqual(2, v.Matches.Items.Count);
                    // A game-data sync: the new catalog may reorder or drop lineups the old rows point at.
                    var fresh = Lineups();
                    var freshItems = Items(fresh);
                    v.Bind(fresh, freshItems, null);
                    Assert.AreEqual(0, v.Matches.Items.Count, "no row of the old catalog stays clickable");
                    Pump(v.PendingTeams);
                    var row = (EndgameRow)v.Matches.Items[0];
                    Assert.AreSame(freshItems.Single(i => i.Id == Flins), row.Members[0]);
                    GC.KeepAlive(host);
                }
                finally { v.Stop(); }
            });
        }

        [TestMethod]
        public void EmptyRosterListsTheSeasonTeamsAndThePickerReturnsToThemSorted()
        {
            RunSta(() =>
            {
                var catalog = Lineups();
                var page = new CharactersPage { GameSource = () => "StarRail", FetchImages = false, PackReady = () => true };
                Pump(page.LoadAsync("StarRail", _ => Task.FromResult(CharacterCatalog.Empty)));
                var window = new Window
                {
                    ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None,
                    Width = 1100, Height = 680, Left = -16000, Top = -16000, Opacity = 0,
                    Content = Host(page, "en-US", "Dark"),
                };
                try
                {
                    window.Show();
                    page.GameSource = () => "Genshin";
                    Pump(page.LoadAsync("Genshin", _ => Task.FromResult(catalog)));
                    Pump(page.PendingSelection);
                    IReadOnlyCollection<string> roster = [];
                    page.EndgameButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    var panel = (EndgameView)page.EndgameHost.Content;
                    panel.Now = () => Start.AddDays(1);
                    panel.Fetch = _ => Task.FromResult(new[] { Mode() });
                    panel.ReadRoster = () => roster;
                    panel.Start();
                    Pump(panel.PendingTeams);
                    window.UpdateLayout();

                    var rows = panel.Matches.Items.Cast<EndgameRow>().ToArray();
                    CollectionAssert.AreEqual(new[] { "First", "Other" }, rows.Select(r => r.Title).ToArray());
                    Assert.IsTrue(rows.All(r => r.Unowned && r.Status == "0 / 4"));
                    Assert.AreEqual(panel.FindResource("Endgame_MissingRoster"), panel.Summary.Text);
                    Assert.IsTrue(panel.Pick.IsVisible);
                    var portrait = Descendants<Grid>(panel.Matches).First(g => g.Width == 32);
                    Assert.AreEqual(0.45, portrait.Opacity, 0.001);

                    panel.Pick.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    window.UpdateLayout();
                    var scan = (GuideScanView)page.ScanHost.Content;
                    Assert.IsTrue(scan.IsVisible);
                    Assert.IsFalse(page.EndgameHost.IsVisible);
                    Assert.AreSame(panel, page.EndgameHost.Content);
                    Assert.AreEqual(catalog.Characters.Count, scan.Choices.Items.Count);
                    Assert.AreEqual(panel.FindResource("Endgame_PickBack"), scan.Back.Content);

                    roster = [Flins, Ineffa, Sucrose, Nahida];
                    scan.Back.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Pump(panel.PendingTeams);
                    window.UpdateLayout();
                    Assert.IsNull(page.ScanHost.Content);
                    Assert.AreSame(panel, page.EndgameHost.Content);
                    Assert.IsTrue(panel.IsVisible);
                    var sorted = panel.Matches.Items.Cast<EndgameRow>().ToArray();
                    CollectionAssert.AreEqual(new[] { "Other", "First" }, sorted.Select(r => r.Title).ToArray());
                    Assert.AreEqual(4, sorted[0].Team.Owned);
                    Assert.IsFalse(sorted.Any(r => r.Unowned));
                    Assert.IsFalse(panel.Pick.IsVisible);
                }
                finally { window.Close(); }
            });
        }

        [TestMethod]
        public void WakeIntoSeasonAndRetryWithoutLosingLastGoodData()
        {
            RunSta(() =>
            {
                var c = Lineups();
                var now = Start.AddDays(-1);
                int calls = 0;
                var v = new EndgameView
                {
                    GetLanguage = () => "en-US", Now = () => now, ReadRoster = () => [Flins],
                    Fetch = _ => Task.FromResult(++calls == 1 ? new[] { Mode(), Mode(Abyss) } : null),
                };
                var host = Host(v, "en-US", "Dark");
                v.Bind(c, Items(c), null);
                v.Start();
                try
                {
                    Assert.AreEqual(v.FindResource("Endgame_Future"), v.Summary.Text);
                    now = Start.AddDays(1);
                    v.Tick();
                    Pump(v.PendingTeams);
                    Assert.AreEqual(2, calls);
                    Assert.AreEqual(2, v.Matches.Items.Count);
                    Assert.AreEqual(v.FindResource("Endgame_Cached"), v.Notice.Text);
                    v.Tick();
                    Assert.AreEqual(2, calls, "no fetch per timer tick");
                    v.Modes.SelectedIndex = 1;
                    Pump(v.PendingTeams);
                    Assert.AreEqual(0, v.Matches.Items.Count);
                    Assert.AreEqual(v.FindResource("Endgame_None"), v.Summary.Text);
                    v.ReadRoster = () => null;
                    v.Modes.SelectedIndex = 0;
                    Pump(v.PendingTeams);
                    Assert.AreEqual(v.FindResource("Char_Finder_ReadError"), v.Summary.Text);
                    GC.KeepAlive(host);
                }
                finally { v.Stop(); }
            });
        }

        // Use bundled public characters and deterministic picks. Never read a player's roster.
        [TestMethod]
        public void RenderPublicSeason()
        {
            if (Environment.GetEnvironmentVariable("KAPTION_RENDER_ENDGAME") != "1")
                Assert.Inconclusive("Set KAPTION_RENDER_ENDGAME=1 after building the landing site.");
            string landing = Path.Combine(RepoRoot(), "landing");
            var modes = EndgameData.Parse(File.ReadAllBytes(Path.Combine(landing, "dist/data/endgame/genshin.json")), Hub);
            Assert.IsNotNull(modes);
            Assert.AreNotEqual(0, modes.Length);
            string file = Path.Combine(landing, "src/data/characters/genshin.json");
            using var stream = File.OpenRead(file);
            var catalog = CharacterCatalog.Load(stream, "genshin");
            Assert.IsFalse(catalog.IsEmpty);
            var items = Items(catalog);
            using var source = JsonDocument.Parse(File.ReadAllBytes(file));
            foreach (var member in source.RootElement.GetProperty("characters").EnumerateArray())
            {
                var item = items.FirstOrDefault(i => i.Id == member.GetProperty("id").ToString());
                var image = member.GetProperty("image").GetString();
                if (item != null && image?.StartsWith("/img/characters/genshin/character/", StringComparison.Ordinal) == true && !image.Contains(".."))
                    item.IconPath = Path.Combine(landing, "public", image[1..]);
            }
            RunSta(() =>
            {
                foreach (var (language, tone, width) in new[] { ("pl-PL", "Light", 690), ("en-US", "Dark", 930) })
                {
                    var current = modes[0].Period(1).Start.AddDays(1);
                    var v = new EndgameView
                    {
                        GetLanguage = () => language, Now = () => current, ReadRoster = () => items.Where((_, i) => i % 2 == 0).Select(i => i.Id).ToArray(),
                        Fetch = _ => Task.FromResult(modes),
                    };
                    var host = Host(v, language, tone);
                    v.Bind(catalog, items, items[0]);
                    v.Start();
                    try
                    {
                        foreach (var mode in modes)
                        {
                            var period = mode.Period(ServerDay.OffsetOf(FarmCardSettings.Region));
                            var actual = DateTimeOffset.UtcNow;
                            current = period.At(actual) == SeasonPhase.Active ? actual : period.Start.AddHours(1);
                            v.Modes.SelectedItem = mode;
                            v.Tick();
                            Pump(v.PendingTeams);
                            Layout(host, width, 850);
                            Assert.AreEqual(mode.Season, v.Season.Text);
                            Assert.AreNotEqual("", v.Summary.Text);
                            Save(Snapshot(host), $"endgame-{tone}-{mode.Slug}.png");
                            Console.WriteLine($"{mode.Slug}: {v.Matches.Items.Count} first rows from {items.Length} characters");
                        }
                    }
                    finally { v.Stop(); }
                }
            });
        }

        [TestMethod]
        public void CancelBeforeArrivalAndIgnoreLateCompletions()
        {
            RunSta(() =>
            {
                var gate = new TaskCompletionSource<EndgameMode[]>();
                CancellationToken captured = default;
                var c = Lineups();
                var v = new EndgameView { Fetch = token => { captured = token; return gate.Task; } };
                v.Bind(c, Items(c), null);
                v.Start();
                var pending = v.PendingFetch;
                v.Stop();
                Assert.IsTrue(captured.IsCancellationRequested);
                v.Fetch = _ => Task.FromResult(Array.Empty<EndgameMode>());
                v.Start();
                gate.SetResult([Mode()]);
                Pump(pending);
                v.Stop();
                Assert.AreEqual(0, v.Modes.Items.Count);
                Assert.AreEqual(Visibility.Collapsed, v.Body.Visibility);
            });
        }
    }
}
