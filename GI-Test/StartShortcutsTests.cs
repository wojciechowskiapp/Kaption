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

        private static readonly string[] Live = { "genshin", "starrail", "zzz", "wuwa", "endfield" };

        private static Button[] Shown(StartShortcuts row) =>
            ((Panel)row.FindName("Tiles")).Children.OfType<Button>().Where(b => b.Visibility == Visibility.Visible).ToArray();

        // Home shortcuts must work before OCR, pack installation or a network connection.
        [TestMethod]
        public void TheRealHomeWindowHasLinksBeforeStartingTheReader()
        {
            RunSta(() =>
            {
                using var license = TestProtection.UseFakeLicense();
                var settings = new Dictionary<string, object> { ["Game"] = "Genshin" };
                var previous = settings.Keys.ToDictionary(key => key, key => Config.Get<object>(key));
                try
                {
                    Config.SetMany(settings);
                    var window = new SettingsWindow("2.5.0", null, 1.0);
                    try
                    {
                        // A screen reader turns a switch without a click, and what it shows must be what is saved.
                        var usage = (CheckBox)window.FindName("SubtitleUsageToggle");
                        bool before = usage.IsChecked == true;
                        ((System.Windows.Automation.Provider.IToggleProvider)new System.Windows.Automation.Peers.CheckBoxAutomationPeer(usage)).Toggle();
                        Assert.AreEqual(!before, usage.IsChecked);
                        Assert.AreEqual(!before, Config.Get(GI_Subtitles.Services.Chat.PlayerChatClient.TrackUsageKey, true));

                        var row = (StartShortcuts)window.FindName("GameShortcuts");
                        Assert.AreEqual(Visibility.Visible, row.Visibility);
                        Assert.AreEqual(8, Shown(row).Length);
                        foreach (Button tile in Shown(row).Where(t => t != row.BuildCard)) Assert.IsNotNull(tile.Tag, tile.Name);
                    }
                    finally { window.Close(); }
                }
                finally { Config.SetMany(previous); }
            });
        }

        // Both game and locale determine which codes a link opens.
        [TestMethod]
        public void EveryGameGetsItsOwnPagesInTheInterfaceLanguage()
        {
            RunSta(() =>
            {
                foreach (string id in Live)
                foreach (string lang in new[] { "pl-PL", "en-US" })
                {
                    var game = CodesSamples.Game(id);
                    var row = new StartShortcuts();
                    row.Apply(game, lang, (_, text) => text);
                    var opened = new List<string>();
                    int cards = 0;
                    row.OpenUrl += opened.Add;
                    row.OpenBuildCard += () => cards++;
                    Button[] tiles = Shown(row);
                    Assert.AreEqual(8, tiles.Length, id);
                    foreach (Button tile in tiles) Click(tile);
                    Click(row.AllTools);

                    bool card = id is "genshin" or "starrail" or "zzz"; // the games the card maker knows
                    Assert.AreEqual(card ? 1 : 0, cards, id);
                    Assert.AreEqual(card ? 8 : 9, opened.Count, id);
                    string site = lang == "pl-PL" ? "https://kaption.one/pl/" : "https://kaption.one/", hub = game.Site.Hub;
                    foreach (string url in opened) StringAssert.StartsWith(url, site);
                    if (lang == "en-US") Assert.IsFalse(opened.Any(u => u.Contains("/pl/")), id);
                    Assert.AreEqual(site + (lang == "pl-PL" ? "kody/" : "codes/") + hub + "/", row.OnlineCodes.Tag);
                    Assert.AreEqual(site + (lang == "pl-PL" ? "postacie/" : "characters/") + hub + "/", row.Builds.Tag);
                    Assert.AreEqual(site + (lang == "pl-PL" ? "gry/" : "games/") + hub + "/", row.AllTools.Tag);
                    Assert.AreEqual(id == "genshin", opened.Any(u => u.Contains("genshin-impact/#primogems")), $"{id}: quest guides are Genshin's");
                }

                // Fall back to the section page if a game has no site pages.
                var none = new StartShortcuts();
                none.Apply(null, "pl-PL", (_, text) => text);
                Assert.AreEqual("https://kaption.one/pl/kody/", none.OnlineCodes.Tag);
                Assert.AreEqual("https://kaption.one/pl/postacie/", none.Builds.Tag);
                Assert.AreEqual("https://kaption.one/pl/", none.AllTools.Tag);
            });
        }

        [TestMethod]
        public void ChangingTheGameKeepsTheKeyboardOnTheSamePlace()
        {
            RunSta(() =>
            {
                // Off-screen input root, WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW. Keep native focus with the player.
                using var source = new HwndSource(new HwndSourceParameters("Shortcuts", 640, 300)
                {
                    PositionX = -32000, PositionY = -32000, WindowStyle = unchecked((int)0x90000000),
                    ExtendedWindowStyle = 0x08000080,
                    TreatAsInputRoot = true, AcquireHwndFocusInMenuMode = false
                });
                var row = new StartShortcuts();
                void Pick(string id) => row.Apply(CodesSamples.Game(id), "en-US", (_, text) => text);
                Pick("genshin");
                var host = new Border { Child = row };
                source.RootVisual = host;
                Layout(host, 640, 300);
                DoEvents();
                InputManager.Current.PushMenuMode(source);
                try
                {
                    Assert.IsTrue(row.Quests.Focus());
                    Pick("wuwa");
                    Assert.IsTrue(row.Banners.IsKeyboardFocused);
                    Assert.IsTrue(row.Planner.Focus());
                    Pick("zzz");
                    Assert.IsTrue(row.BuildCard.IsKeyboardFocused);
                    Assert.IsTrue(row.Library.Focus());
                    Pick("genshin");
                    Assert.IsTrue(row.Library.IsKeyboardFocused, "a tile that stays keeps the keyboard");
                }
                finally { InputManager.Current.PopMenuMode(source); }
            });
        }

        [TestMethod]
        public void HomeShowsCodesAndTheSiteWithoutScrolling_AndNothingIsCutOff()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string lang in new[] { "pl-PL", "en-US" })
                foreach (string palette in new[] { "Light", "Dark" })
                {
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", lang, out var window, palette);
                    ShellRenderTests.Fill(host, window, ShellRenderTests.Scene.Stopped, lang);
                    ((UIElement)window.FindName("WhatsNewCard")).Visibility = Visibility.Collapsed;
                    var row = (StartShortcuts)window.FindName("GameShortcuts");
                    var card = (GameCodesCard)window.FindName("CodesCard");
                    var scroller = (ScrollViewer)window.FindName("StartScroller");
                    var game = CodesSamples.Game("genshin");
                    var culture = new CultureInfo(lang);
                    string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                    row.Apply(game, lang, L);
                    card.Apply(CodesCardModel.Build(game, RedeemCodeList.Parse(CodesSamples.Genshin, "genshin"), CodesSamples.Now, CodesSamples.Now,
                        TimeSpan.FromDays(1), lang, culture, words: GameCodesCard.DateWords(L)), false, L, culture);

                    Layout(host, 1180, 780);
                    Point At(FrameworkElement e) => e.TranslatePoint(new Point(0, e.ActualHeight), scroller);
                    Assert.IsTrue(At(card).Y <= scroller.ViewportHeight, $"{lang}: the codes end at {At(card).Y:0} of {scroller.ViewportHeight:0}");
                    Assert.IsTrue(At(row.OnlineCodes).Y <= scroller.ViewportHeight, $"{lang}: the first tiles end at {At(row.OnlineCodes).Y:0} of {scroller.ViewportHeight:0}");
                    written.Add(Save(Snapshot(host), $"start-site-{lang}-{palette}.png"));

                    foreach (double width in new[] { 1180.0, 960.0 })
                    {
                        Layout(host, width, 780);
                        foreach (Button tile in Shown(row))
                        {
                            Assert.IsTrue(tile.TranslatePoint(new Point(tile.ActualWidth, 0), row).X <= row.ActualWidth + 0.5, $"{tile.Name} at {width}");
                            foreach (var text in Descendants<TextBlock>(tile))
                                Assert.IsTrue(text.TranslatePoint(new Point(0, text.ActualHeight), tile).Y <= tile.ActualHeight, $"{tile.Name}: \"{text.Text}\" is cut off at {width}");
                        }
                    }
                    written.Add(Save(Snapshot(host), $"start-site-narrow-{lang}-{palette}.png"));

                    ((UIElement)window.FindName("StartGamePicker")).Visibility = Visibility.Visible;
                    Layout(host, 1180, 780);
                    written.Add(Save(Snapshot(host), $"start-games-{lang}-{palette}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }
    }
}
