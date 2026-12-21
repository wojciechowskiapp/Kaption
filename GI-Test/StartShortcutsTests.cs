using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using GI_Subtitles.Services.Codes;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Config = GI_Subtitles.Core.Config.Config;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    [TestClass]
    public class StartShortcutsTests
    {
        private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        // The owner's rule: Home shows one row of links at the default window size, no second line.
        private static void AssertOneLine(StartShortcuts row, params Button[] links)
        {
            foreach (var link in links)
                Assert.AreEqual(links[0].TranslatePoint(new Point(), row).Y, link.TranslatePoint(new Point(), row).Y, 0.5,
                    $"{link.Name} wrapped to a second line");
        }

        [TestMethod]
        public void TheRealHomeWindowHasLinksBeforeStartingTheReader()
        {
            RunSta(() =>
            {
                using var license = TestProtection.UseFakeLicense();
                var settings = new Dictionary<string, object>
                {
                    ["Game"] = "Genshin", [LearnPlan.TrackKey] = "business", [LearnPlan.MinutesKey] = 40
                };
                var previous = settings.Keys.ToDictionary(key => key, key => Config.Get<object>(key));
                try
                {
                    Config.SetMany(settings);
                    var window = new SettingsWindow("2.5.0", null, 1.0);
                    try
                    {
                        var row = (StartShortcuts)window.FindName("GameShortcuts");
                        Assert.AreEqual(Visibility.Visible, row.Visibility);
                        Assert.AreEqual(Visibility.Visible, row.Library.Visibility);
                        Assert.AreEqual(Visibility.Visible, row.Quests.Visibility);
                        Assert.AreEqual(Visibility.Visible, row.OnlineCodes.Visibility);
                        Assert.IsNotNull(row.Library.Tag);
                        Assert.IsNotNull(row.LessonUrl);
                        var lesson = new Uri(row.LessonUrl()).Fragment[1..].Split('&');
                        CollectionAssert.Contains(lesson, "study=business");
                        CollectionAssert.Contains(lesson, "minutes=40");
                    }
                    finally { window.Close(); }
                }
                finally { Config.SetMany(previous); }
            });
        }

        [TestMethod]
        public void TheKeyboardFollowsTheFocusedActionDuringARefresh()
        {
            RunSta(() =>
            {
                // Off-screen input root, WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW. Keep native focus with the player.
                using var source = new HwndSource(new HwndSourceParameters("Shortcuts", 640, 90)
                {
                    PositionX = -32000, PositionY = -32000, WindowStyle = unchecked((int)0x90000000),
                    ExtendedWindowStyle = 0x08000080,
                    TreatAsInputRoot = true, AcquireHwndFocusInMenuMode = false
                });
                var row = new StartShortcuts();
                var card = new GameCodesCard();
                var game = CodesSamples.Game("genshin");
                var now = CodesSamples.Now;
                var ready = CodesCardModel.Build(game, RedeemCodeList.Parse(CodesSamples.Genshin, "genshin"),
                    now, now, TimeSpan.FromDays(1), "en-US", CultureInfo.InvariantCulture);
                var stale = CodesCardView.Hidden(CodesCardHidden.Stale);
                void Update(CodesCardView view)
                {
                    card.Apply(view, false, (_, text) => text, CultureInfo.InvariantCulture);
                    row.Apply(game, card, "en-US");
                }
                Update(stale);
                var host = new Border { Child = row };
                source.RootVisual = host;
                Layout(host, 640, 90);
                DoEvents();
                InputManager.Current.PushMenuMode(source);
                try
                {
                    Assert.IsTrue(row.OnlineCodes.Focus());
                    Update(ready);
                    Assert.IsTrue(row.LocalCodes.IsKeyboardFocused);
                    Update(stale);
                    Assert.IsTrue(row.OnlineCodes.IsKeyboardFocused);
                    Assert.IsTrue(row.Library.Focus());
                    Update(ready);
                    Assert.IsTrue(row.Library.IsKeyboardFocused);
                    Assert.IsTrue(row.Quests.Focus());
                    row.Apply(CodesSamples.Game("starrail"), card, "en-US");
                    Assert.IsTrue(row.Library.IsKeyboardFocused);
                    Assert.IsTrue(row.AllTools.Focus());
                    row.Apply(null, card, "en-US");
                    Assert.IsTrue(row.Library.IsKeyboardFocused);
                }
                finally { InputManager.Current.PopMenuMode(source); }
            });
        }

        [TestMethod]
        public void StartOffersDirectLinksBeforeAnyReadAndAfterAListExpires()
        {
            RunSta(() =>
            {
                foreach (string lang in new[] { "pl-PL", "en-US" })
                foreach (string palette in new[] { "Light", "Dark" })
                {
                    bool pl = lang == "pl-PL";
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", lang, out var window, palette);
                    ShellRenderTests.Fill(host, window, ShellRenderTests.Scene.Stopped, lang);
                    Layout(host, 960, 640);
                    var row = (StartShortcuts)window.FindName("GameShortcuts");
                    Assert.IsNotNull(row);
                    var card = (GameCodesCard)window.FindName("CodesCard");
                    var game = CodesSamples.Game("genshin");
                    var opened = new List<string>();
                    row.OpenUrl += opened.Add;
                    string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                    foreach (var why in new[] { CodesCardHidden.NotRead, CodesCardHidden.NoActive, CodesCardHidden.Stale, CodesCardHidden.NeverChecked })
                    {
                        card.Apply(CodesCardView.Hidden(why), false, L, new CultureInfo(lang));
                        row.Apply(game, card, lang);
                        Layout(host, 960, 640);
                        opened.Clear();
                        var links = new[] { row.OnlineCodes, row.Quests, row.Library, row.Learn, row.AllTools };
                        foreach (var link in links)
                        {
                            Assert.AreEqual(Visibility.Visible, link.Visibility);
                            Assert.IsTrue(link.IsTabStop && link.Focusable && link.FocusVisualStyle != null);
                            Assert.IsFalse(string.IsNullOrEmpty(AutomationProperties.GetHelpText(link)));
                            Assert.IsTrue(link.ActualWidth >= link.DesiredSize.Width - link.Margin.Left - link.Margin.Right - 1);
                            Click(link);
                        }
                        AssertOneLine(row, links);
                        Assert.AreEqual(Visibility.Collapsed, row.LocalCodes.Visibility);
                        CollectionAssert.AreEqual(new[] {
                            pl ? "https://kaption.one/pl/kody/genshin-impact/" : "https://kaption.one/codes/genshin-impact/",
                            pl ? "https://kaption.one/pl/questy/genshin-impact/#primogems" : "https://kaption.one/quests/genshin-impact/#primogems",
                            pl ? "https://kaption.one/pl/biblioteka/" : "https://kaption.one/library/",
                            pl ? "https://learn.kaption.one/pl/" : "https://learn.kaption.one/",
                            pl ? "https://kaption.one/pl/gry/genshin-impact/" : "https://kaption.one/games/genshin-impact/"
                        }, opened);
                    }
                    // Dropping the configured link loses the player's chosen path and duration.
                    const string selected = "https://learn.kaption.one/#study=business&minutes=40&topic=general&pick=5";
                    row.LessonUrl = () => selected;
                    Click(row.Learn);
                    Assert.AreEqual(selected, opened[^1]);
                    row.LessonUrl = null;
                    Save(Snapshot(host), $"start-tools-{lang}-{palette}.png");
                    row.Width = 280;
                    Layout(host, 960, 640);
                    Assert.IsTrue(row.ActualHeight > 64, "At a narrow width, links wrap rather than clip");
                    foreach (var link in new[] { row.Quests, row.Library, row.Learn, row.OnlineCodes, row.AllTools })
                        Assert.IsTrue(link.TranslatePoint(new Point(link.ActualWidth, 0), row).X <= row.Width);
                    Assert.IsTrue(row.OnlineCodes.TranslatePoint(new Point(), row).Y < row.OnlineCodes.ActualHeight,
                        "Codes stays on the first line at 280 DIPs.");
                    row.ClearValue(FrameworkElement.WidthProperty);
                    row.Apply(game, card, pl ? "en-US" : "pl-PL");
                    Click(row.Library);
                    StringAssert.EndsWith(opened[^1], pl ? "/library/" : "/pl/biblioteka/");
                    row.Apply(CodesSamples.Game("starrail"), card, lang);
                    Assert.AreEqual(Visibility.Collapsed, row.Quests.Visibility);
                    Click(row.OnlineCodes);
                    StringAssert.EndsWith(opened[^1], "/honkai-star-rail/");
                    Click(row.AllTools);
                    Assert.AreEqual(pl ? "https://kaption.one/pl/gry/honkai-star-rail/" : "https://kaption.one/games/honkai-star-rail/", opened[^1]);
                    row.Apply(null, card, lang);
                    Assert.AreEqual(Visibility.Collapsed, row.OnlineCodes.Visibility);
                    Assert.AreEqual(Visibility.Collapsed, row.AllTools.Visibility);
                    Assert.AreEqual(Visibility.Visible, row.Library.Visibility);
                }
            });
        }

        [TestMethod]
        public void ACheckedListOpensAndFocusesTheExistingCardWithoutLaunchingTheBrowser()
        {
            string path = Environment.GetEnvironmentVariable("KAPTION_TEST_CODES_FILE");
            var list = RedeemCodeList.Parse(string.IsNullOrEmpty(path) ? CodesSamples.Genshin : File.ReadAllText(path), "genshin");
            var now = string.IsNullOrEmpty(path) ? CodesSamples.Now : DateTimeOffset.UtcNow;
            RunSta(() =>
            {
                var host = LoadLooseWindow("Views/SettingsWindow.xaml", "pl-PL", out var window, "Dark");
                ShellRenderTests.Fill(host, window, ShellRenderTests.Scene.Stopped, "pl-PL");
                var row = (StartShortcuts)window.FindName("GameShortcuts");
                var card = (GameCodesCard)window.FindName("CodesCard");
                var game = CodesSamples.Game("genshin");
                string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                var culture = new CultureInfo("pl-PL");
                card.Apply(CodesCardModel.Build(game, list, now, now, TimeSpan.FromDays(1), "pl-PL", culture,
                    words: GameCodesCard.DateWords(L)), true, L, culture);
                row.Apply(game, card, "pl-PL");
                row.OpenUrl += _ => Assert.Fail("Unexpected browser launch");
                UIElement focus = null;
                card.FocusControl = target => { focus = target; return true; };
                int changes = 0;
                card.FoldChanged += folded => { Assert.IsFalse(folded); changes++; };
                Layout(host, 960, 640);
                Assert.AreEqual(Visibility.Visible, row.LocalCodes.Visibility);
                Assert.AreEqual(Visibility.Collapsed, row.OnlineCodes.Visibility);
                AssertOneLine(row, row.LocalCodes, row.Quests, row.Library, row.Learn, row.AllTools);
                Save(Snapshot(host), "start-tools-ready.png");
                row.Width = 280;
                Layout(host, 960, 640);
                Assert.IsTrue(row.LocalCodes.TranslatePoint(new Point(), row).Y < row.LocalCodes.ActualHeight,
                    "Active codes stays on the first line at 280 DIPs.");
                row.ClearValue(FrameworkElement.WidthProperty);
                Layout(host, 960, 640);
                Click(row.LocalCodes);
                Assert.AreEqual(card.FindName("FoldToggle"), focus);
                Assert.IsFalse(card.IsFolded);
                Click(row.LocalCodes);
                Assert.AreEqual(1, changes);
                Layout(host, 960, 640);
                Assert.IsTrue(((ScrollViewer)window.FindName("StartScroller")).VerticalOffset > 0);
                Save(Snapshot(host), "start-tools-open.png");
                row.Apply(CodesSamples.Game("starrail"), card, "pl-PL");
                Assert.AreEqual(Visibility.Collapsed, row.LocalCodes.Visibility);
                Assert.AreEqual(Visibility.Visible, row.OnlineCodes.Visibility);
                Click(row.LocalCodes);
                Assert.AreEqual(1, changes);
            });
        }
    }
}
