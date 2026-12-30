using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Notices;
using GI_Subtitles.Services.Notices.WhatsNew;
using GI_Subtitles.Services.Today;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    [TestClass]
    public class WhatsNewRenderTests
    {
        private static readonly string[] Langs = { "pl-PL", "en-US" };

        private static GameManifest Game(string id) => GameRegistry.Current.FindByWireId(id);

        private static Border Host(UIElement child, string palette, string lang)
        {
            var host = new Border { Child = child, Padding = new Thickness(24, 8, 24, 24), UseLayoutRounding = true, SnapsToDevicePixels = true };
            host.Resources.MergedDictionaries.Add(Dictionary("Themes/Tokens.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary($"Themes/Palette.{palette}.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary("Resources/ModernStyles.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary("Themes/Shell.xaml"));
            foreach (var d in Strings(lang)) host.Resources.MergedDictionaries.Add(d);
            host.SetResourceReference(Border.BackgroundProperty, "BgBrush");
            return host;
        }

        // Model an update with no recorded choices and only the daily notice enabled.
        private static WhatsNewInputs Updated(GameManifest game, Func<string, bool> featureOn = null) => new()
        {
            Game = game.Id,
            Meets = r => SettingsWindow.WhatsNewMeets(r, game),
            FeatureOn = featureOn ?? (f => f == WhatsNewFeatures.DayNotice),
        };

        // Use the 2.6.1 fixture to keep newer announcements from displacing the rows under test.
        private static readonly WhatsNewCatalog Release261 =
            new(WhatsNewCatalog.Default.Entries.Where(e => e.Since == new Version(2, 6, 1)));

        private static IReadOnlyList<WhatsNewRow> LeadRows(GameManifest game, string lang, Func<string, string, string> l, Func<string, bool> featureOn = null)
        {
            WhatsNewInputs inputs = Updated(game, featureOn);
            WhatsNewPlan plan = WhatsNewPlanner.Lead(Release261, inputs);
            Assert.AreEqual(WhatsNewPlanState.Show, plan.State, game.Id);
            return WhatsNewRows.Build(plan.Rows, lang == "pl-PL", SettingsWindow.WhatsNewValues(game, l, new CultureInfo(lang)), inputs.FeatureOn);
        }

        private static IReadOnlyList<WhatsNewRow> ListRows(GameManifest game, string lang, Func<string, string, string> l, Func<string, bool> featureOn) =>
            WhatsNewRows.Build(WhatsNewPlanner.List(Release261, Updated(game, featureOn)), lang == "pl-PL",
                SettingsWindow.WhatsNewValues(game, l, new CultureInfo(lang)), featureOn);

        [TestMethod]
        public void RendersTheCardAfterAnUpdate_ForEveryGame()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string game in new[] { "genshin", "starrail", "zzz", "wuwa" })
                foreach (string lang in Langs)
                foreach (string palette in WindowRenderTests.Palettes)
                {
                    var card = new WhatsNewLead();
                    Border host = Host(card, palette, lang);
                    string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                    var rows = LeadRows(Game(game), lang, L);
                    Assert.IsTrue(rows.Count is >= 2 and <= WhatsNewPlanner.MaxRows, $"{game}: {rows.Count} rows");
                    // Games without measured stamina screens must not advertise the timer.
                    Assert.AreEqual(game != "zzz", rows.Any(r => r.Entry.Feature == WhatsNewFeatures.StaminaNotice), game);
                    Assert.IsTrue(rows.Any(r => r.Entry.Feature == WhatsNewFeatures.DayNotice), $"{game}: every game has a day's notice to hear of");

                    card.Apply(rows, list: false, L);
                    Assert.AreEqual(Visibility.Visible, card.Visibility);
                    Layout(host, 912 + 48);
                    AssertFits(card, $"{game}-{lang}-{palette}");
                    foreach (WhatsNewLead.RowModel row in card.Shown)
                    {
                        Assert.AreEqual(row.Row.IsAsk ? Visibility.Visible : Visibility.Collapsed, row.AskVisibility, row.Row.Entry.Id);
                        Assert.AreEqual(Visibility.Collapsed, row.SwitchVisibility, "no switches on the card after an update");
                    }
                    Assert.AreEqual(L("WhatsNew_Eyebrow", null), ((TextBlock)card.FindName("Heading")).Text);
                    written.Add(Save(Snapshot(host), $"whatsnew-lead-{game}-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        // Play statistics start once the player was told, so a row below the fold must not count as told.
        [TestMethod]
        public void ARowBelowTheFold_IsNotInViewUntilThePlayerScrollsToIt()
        {
            RunSta(() =>
            {
                var card = new WhatsNewLead();
                var page = new ScrollViewer { Content = Host(card, "Dark", "en-US"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                var rows = LeadRows(Game("genshin"), "en-US", (_, fallback) => fallback);
                card.Apply(rows, list: false, (_, fallback) => fallback);
                using var source = new System.Windows.Interop.HwndSource(
                    new System.Windows.Interop.HwndSourceParameters("test", 900, 300) { WindowStyle = unchecked((int)0x90000000), PositionX = -30000 }) { RootVisual = page };
                DoEvents();
                Assert.IsTrue(page.ScrollableHeight > 0);
                Assert.IsFalse(card.IsInView(r => r == rows[^1], page));
                page.ScrollToEnd();
                DoEvents();
                Assert.IsTrue(card.IsInView(r => r == rows[^1], page));
            });
        }

        // Simulate updating from 2.6.2 with hints on and no prior choice about Windows startup.
        [TestMethod]
        public void RendersTheNewestReleasesCard_ForTwoGames()
        {
            var written = new List<string>();
            WhatsNewCatalog shipped = WhatsNewCatalog.Default;
            var newest = new WhatsNewCatalog(shipped.Entries.Where(e => e.Since == shipped.Level));
            RunSta(() =>
            {
                foreach (string game in new[] { "genshin", "starrail" })
                foreach (string lang in Langs)
                foreach (string palette in WindowRenderTests.Palettes)
                {
                    var card = new WhatsNewLead();
                    Border host = Host(card, palette, lang);
                    string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                    WhatsNewInputs inputs = Updated(Game(game), f => f is WhatsNewFeatures.InGameHints or WhatsNewFeatures.StartWithWindows);
                    WhatsNewPlan plan = WhatsNewPlanner.Lead(newest, inputs);
                    Assert.AreEqual(WhatsNewPlanState.Show, plan.State, game);
                    Assert.IsTrue(plan.Rows.Count is >= 1 and <= WhatsNewPlanner.MaxRows, $"{game}: {plan.Rows.Count} rows");
                    var rows = WhatsNewRows.Build(plan.Rows, lang == "pl-PL", SettingsWindow.WhatsNewValues(Game(game), L, new CultureInfo(lang)), inputs.FeatureOn);
                    Assert.AreEqual(plan.Rows.Count, rows.Count, $"{game}: every row has its words");

                    var also = WhatsNewPlanner.List(newest, inputs).Where(e => !plan.Rows.Contains(e)).Select(e => e.Text(lang == "pl-PL").Title).ToList();
                    card.Apply(rows, list: false, L, also);
                    foreach (var row in card.Shown.Where(r => r.Row.Entry.Picture != null))
                    {
                        for (int i = 0; i < 100 && row.Picture == null; i++) { System.Threading.Thread.Sleep(20); DoEvents(); }
                        Assert.IsNotNull(row.Picture, $"{row.Row.Entry.Id}: its picture is in the app");
                    }
                    Layout(host, 912 + 48);
                    AssertFits(card, $"release-{game}-{lang}-{palette}");
                    written.Add(Save(Snapshot(host), $"whatsnew-release-{game}-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        [TestMethod]
        public void RendersARowTurnedOn_AndTheListFromHelp()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string lang in Langs)
                foreach (string palette in WindowRenderTests.Palettes)
                {
                    var card = new WhatsNewLead();
                    Border host = Host(card, palette, lang);
                    string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                    var rows = LeadRows(Game("genshin"), lang, L);
                    card.Apply(rows, list: false, L);
                    card.MarkDone(rows[0]);
                    Layout(host, 912 + 48);
                    AssertFits(card, $"done-{lang}-{palette}");
                    Assert.AreEqual(Visibility.Visible, card.Shown[0].DoneVisibility);
                    Assert.AreEqual(Visibility.Collapsed, card.Shown[0].AskVisibility);
                    written.Add(Save(Snapshot(host), $"whatsnew-turned-on-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png"));

                    var list = new WhatsNewLead();
                    Border listHost = Host(list, palette, lang);
                    string LL(string key, string fallback) => listHost.TryFindResource(key) as string ?? fallback;
                    Func<string, bool> on = f => f is WhatsNewFeatures.DayNotice or WhatsNewFeatures.StaminaNotice;
                    var all = ListRows(Game("genshin"), lang, LL, on);
                    Assert.AreEqual(Release261.Entries.Count(e => e.Games.Count == 0 || e.Games.Contains("genshin")), all.Count,
                        "Genshin has every entry that is not another game's");
                    list.Apply(all, list: true, LL);
                    Layout(listHost, 912 + 48);
                    AssertFits(list, $"list-{lang}-{palette}");
                    Assert.IsTrue(list.IsList);
                    foreach (WhatsNewLead.RowModel row in list.Shown)
                    {
                        Assert.AreEqual(Visibility.Collapsed, row.AskVisibility, "the list asks nothing");
                        Assert.AreEqual(Visibility.Visible, row.SwitchVisibility, row.Row.Entry.Id);
                        Assert.AreEqual(on(row.Row.Entry.Feature), row.SwitchOn, row.Row.Entry.Id);
                    }
                    Assert.AreEqual(LL("WhatsNew_List_Eyebrow", null), ((TextBlock)list.FindName("Heading")).Text);
                    written.Add(Save(Snapshot(listHost), $"whatsnew-list-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        [TestMethod]
        public void TheCardReportsWhatThePlayerClicked_AndNothingElse()
        {
            RunSta(() =>
            {
                var card = new WhatsNewLead();
                Border host = Host(card, "Dark", "en-US");
                string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                var rows = LeadRows(Game("genshin"), "en-US", L);
                var log = new List<string>();
                card.TurnOnRequested += r => log.Add("on:" + r.Entry.Feature);
                card.NotNowRequested += r => log.Add("later:" + r.Entry.Feature);
                card.NeverRequested += r => log.Add("never:" + r.Entry.Feature);
                card.ActionRequested += r => log.Add("action:" + r.Entry.Action);
                card.CloseRequested += () => log.Add("close");
                card.Emptied += () => log.Add("empty");
                card.Apply(rows, list: false, L);
                Layout(host, 960);
                Assert.AreEqual(0, log.Count, "drawing the card answers nothing");

                Button Find(string text, int nth = 0) => Descendants<Button>(card).Where(b => OnScreen(b) && Equals(b.Content, text)).ElementAt(nth);
                void Click(ButtonBase b) => b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                Click(Find(L("WhatsNew_TurnOn", null)));
                Click(Find(L("WhatsNew_NotNow", null), 1));
                Click(Find(rows[1].ActionLabel));
                CollectionAssert.AreEqual(new[] { "on:" + WhatsNewFeatures.StaminaNotice, "later:" + WhatsNewFeatures.StartWithWindows, "action:" + WhatsNewActions.TodayCard }, log);

                card.MarkDone(rows[0]);
                card.Remove(rows[2]);
                Layout(host, 960);
                Assert.AreEqual(2, card.Shown.Count);
                Assert.AreEqual(0, Descendants<Button>(card).Count(b => OnScreen(b) && Equals(b.Content, L("WhatsNew_TurnOn", null))), "no question is left");
                Assert.AreEqual(Visibility.Visible, card.Visibility);

                // The first row leaving hands "first" to the next: no rule above the top row.
                card.Remove(rows[0]);
                Assert.AreEqual(Visibility.Collapsed, card.Shown[0].RuleVisibility);
                card.Remove(rows[1]);
                Assert.AreEqual(Visibility.Collapsed, card.Visibility);
                Assert.AreEqual("empty", log.Last());

                // "Got it" only reports; the host decides what closing means.
                card.Apply(rows, list: false, L);
                Layout(host, 960);
                log.Clear();
                Click((Button)card.FindName("DoneButton"));
                CollectionAssert.AreEqual(new[] { "close" }, log);

                // The switch must reflect what the host accepted, even when it refuses a change.
                bool? asked = null;
                card.SwitchRequested += (r, on) => asked = on;
                card.Apply(ListRows(Game("genshin"), "en-US", L, _ => false), list: true, L);
                Layout(host, 960);
                CheckBox toggle = Descendants<CheckBox>(card).First(OnScreen);
                // OnToggle preserves the binding for both click and keyboard input.
                toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                Assert.AreEqual(true, asked, "the click asks for on");
                Assert.AreEqual(false, toggle.IsChecked, "and stays off until the host says it took");
                card.SetSwitch(card.Shown[0].Row, true);
                Assert.AreEqual(true, toggle.IsChecked);

                card.SyncSwitches(f => f == WhatsNewFeatures.DayNotice);
                Assert.AreEqual(false, toggle.IsChecked, "the stamina row follows the setting");
                foreach (WhatsNewLead.RowModel row in card.Shown)
                    Assert.AreEqual(row.Row.Entry.Feature == WhatsNewFeatures.DayNotice, row.SwitchOn, row.Row.Entry.Id);

                card.Apply(Array.Empty<WhatsNewRow>(), list: false, L);
                Assert.AreEqual(Visibility.Collapsed, card.Visibility, "nothing to say: no card");
            });
        }

        [TestMethod]
        public void TheListsSwitches_AnswerToAScreenReadersToggle_AndStayQuietWhenOnlyDrawnOrSynced()
        {
            RunSta(() =>
            {
                var card = new WhatsNewLead();
                Border host = Host(card, "Dark", "en-US");
                string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                var requests = new List<(string Feature, bool On)>();
                card.SwitchRequested += (r, on) => requests.Add((r.Entry.Feature, on));

                card.Apply(ListRows(Game("genshin"), "en-US", L, f => f is WhatsNewFeatures.DayNotice or WhatsNewFeatures.StaminaNotice), list: true, L);
                Layout(host, 960);
                var toggles = Descendants<CheckBox>(card).Where(OnScreen).ToList();
                Assert.AreEqual(card.Shown.Count, toggles.Count, "a switch per row");
                Assert.AreEqual(0, requests.Count, "drawing the list is not the player asking");
                // Refreshing after an external settings change must not send a new request.
                card.SyncSwitches(f => f == WhatsNewFeatures.DayNotice);
                Assert.AreEqual(0, requests.Count, "a switch following its setting is not the player asking");

                // A screen reader flips "Start Kaption with Windows" through UI Automation's Toggle pattern: no click.
                CheckBox windows = toggles.Single(t => ((WhatsNewLead.RowModel)t.DataContext).Row.Entry.Feature == WhatsNewFeatures.StartWithWindows);
                var provider = (IToggleProvider)UIElementAutomationPeer.CreatePeerForElement(windows).GetPattern(PatternInterface.Toggle);
                Assert.AreEqual(ToggleState.Off, provider.ToggleState);
                provider.Toggle();
                CollectionAssert.AreEqual(new[] { (WhatsNewFeatures.StartWithWindows, true) }, requests, "the host is asked to turn it on");
                Assert.AreEqual(ToggleState.Off, provider.ToggleState, "announced as on only once the host says the setting took");

                card.SyncSwitches(f => f is WhatsNewFeatures.DayNotice or WhatsNewFeatures.StartWithWindows);
                Assert.AreEqual(ToggleState.On, provider.ToggleState);
                Assert.AreEqual(1, requests.Count);

                provider.Toggle();
                Assert.AreEqual((WhatsNewFeatures.StartWithWindows, false), requests.Last());
                Assert.AreEqual(ToggleState.On, provider.ToggleState);
                provider.Toggle();
                Assert.AreEqual(3, requests.Count);
                Assert.AreEqual((WhatsNewFeatures.StartWithWindows, false), requests.Last());
            });
        }

        [TestMethod]
        public void RendersTheCardOnTheStartPage()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in WindowRenderTests.Palettes)
                foreach (string lang in Langs)
                {
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", lang, out var window, palette);
                    ShellRenderTests.Fill(host, window, ShellRenderTests.Scene.Stopped, lang);
                    string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                    var card = (WhatsNewLead)window.FindName("WhatsNewLeadCard");
                    Assert.IsNotNull(card, "the Start page holds the card");
                    card.Apply(LeadRows(Game("genshin"), lang, L), list: false, L);
                    Layout(host, 1280, 1100);
                    var stack = (StackPanel)window.FindName("StartOnceCards");
                    Assert.AreSame(card, ((Decorator)stack.Children[0]).Child);
                    Assert.AreEqual(1, stack.Children.Cast<UIElement>().Count(c => c.Visibility == Visibility.Visible), "one card at a time");
                    written.Add(Save(Snapshot(host), $"whatsnew-start-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        // Windows draws the balloon. Only its text comes from the app.
        [TestMethod]
        public void RendersTheNoticeWords()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string lang in Langs)
                {
                    var stack = new StackPanel();
                    Border host = Host(stack, "Dark", lang);
                    string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                    var culture = new CultureInfo(lang);
                    var now = new DateTimeOffset(2026, 11, 11, 9, 0, 0, TimeSpan.Zero);
                    GameManifest genshin = Game("genshin"), hsr = Game("starrail");
                    FarmCardModel mine = FarmCardSamples.Model(FarmCardSamples.Wednesday, hasUid: true, lang: lang);
                    FarmCardModel open = FarmCardSamples.Model(FarmCardSamples.Wednesday, hasUid: false, lang: lang);
                    string resinFull = DayNoticeContent.Stamina(TodayCardBuilder.Stamina(genshin, new(genshin.Stamina.Max - 10, now.AddHours(-20), 0), null, now, lang),
                        now, now.AddHours(18), L, culture);
                    string powerFull = DayNoticeContent.Stamina(TodayCardBuilder.Stamina(hsr, new(hsr.Stamina.Max - 5, now.AddHours(-9), 0), null, now, lang),
                        now, now.AddHours(18), L, culture);
                    string lastDay = DayNoticeContent.EndsToday(new[] { new TodayPeriod("banner", lang == "pl-PL" ? "Banner Castorice" : "Castorice's banner", "", now.AddHours(6), "https://kaption.one/news/x/") },
                        now, now.AddHours(18), L, culture);

                    var notices = new List<(string Title, string Body)>();
                    void Add(DayNoticeText t)
                    {
                        Assert.IsNotNull(t);
                        Assert.IsTrue(t.Title.Length <= DayNoticeBuilder.MaxTitle && t.Body.Length <= DayNoticeBuilder.MaxBody, t.Body);
                        notices.Add((t.Title, t.Body));
                    }
                    // With the UID saved: who needs what, and the pool that filled overnight.
                    Add(DayNoticeBuilder.Build(new[] { new DayNoticeSection("genshin", genshin.Name, new[] { DayNoticeContent.Books(mine, L, culture), resinFull }, true) },
                        mine.Weekday, L, culture));
                    // Without one: what is open, and how to get names.
                    Add(DayNoticeBuilder.Build(new[] { new DayNoticeSection("genshin", genshin.Name, new[] { DayNoticeContent.Books(open, L, culture) }, true) },
                        open.Weekday, L, culture));
                    Add(DayNoticeBuilder.Build(new[]
                    {
                        new DayNoticeSection("genshin", genshin.Name, new[] { DayNoticeContent.Books(mine, L, culture) }, true),
                        new DayNoticeSection("starrail", hsr.Name, new[] { powerFull, lastDay }, false),
                    }, mine.Weekday, L, culture));
                    var titles = LeadRows(genshin, lang, L).Select(r => r.Title).ToList();
                    notices.Add((L("WhatsNew_Tray_Title", null),
                        string.Format(culture, L("WhatsNew_Tray_Body_More", null), titles[0], titles.Count - 1)));

                    foreach (var (title, body) in notices)
                    {
                        Assert.IsFalse(string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(body));
                        var box = new Border { Margin = new Thickness(0, 16, 0, 0), Padding = new Thickness(16, 12, 16, 12), CornerRadius = new CornerRadius(8), Width = 380, HorizontalAlignment = HorizontalAlignment.Left };
                        box.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
                        var lines = new StackPanel();
                        var app = new TextBlock { Text = "Kaption", FontSize = 12, Margin = new Thickness(0, 0, 0, 6) };
                        app.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
                        var head = new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
                        head.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
                        var text = new TextBlock { Text = body, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
                        text.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                        lines.Children.Add(app);
                        lines.Children.Add(head);
                        lines.Children.Add(text);
                        box.Child = lines;
                        stack.Children.Add(box);
                    }
                    Layout(host, 380 + 48);
                    written.Add(Save(Snapshot(host), $"day-notice-{lang.Substring(0, 2)}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        // Check every ancestor for collapse because IsVisible needs a window.
        private static bool OnScreen(FrameworkElement e)
        {
            if (e.ActualWidth <= 0 || e.ActualHeight <= 0) return false;
            for (DependencyObject d = e; d != null; d = System.Windows.Media.VisualTreeHelper.GetParent(d))
                if (d is UIElement u && u.Visibility != Visibility.Visible) return false;
            return true;
        }

        private static void AssertFits(FrameworkElement card, string name)
        {
            int texts = 0;
            foreach (var t in Descendants<TextBlock>(card).Where(OnScreen))
            {
                var box = t.TransformToAncestor(card).TransformBounds(new Rect(0, 0, t.ActualWidth, t.ActualHeight));
                Assert.IsTrue(box.Right <= card.ActualWidth + 0.5, $"{name}: \"{t.Text}\" runs past the card ({box.Right:0} > {card.ActualWidth:0})");
                texts++;
            }
            Assert.IsTrue(texts >= 5, $"{name}: the check looked at {texts} texts");
            foreach (var b in Descendants<ButtonBase>(card).Where(OnScreen))
            {
                var box = b.TransformToAncestor(card).TransformBounds(new Rect(0, 0, b.ActualWidth, b.ActualHeight));
                Assert.IsTrue(box.Right <= card.ActualWidth + 0.5 && box.Left >= -0.5, $"{name}: a button runs past the card");
            }
        }
    }
}
