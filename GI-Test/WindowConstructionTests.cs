using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Services.QuickTranslate;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;
// GI_Test.Config shadows the app's Config used by the windows.
using AppConfig = GI_Subtitles.Core.Config.Config;

namespace GI_Test
{
    // Loose XAML renders skip handlers. During InitializeComponent a default can overwrite saved choices
    // or fire before Settings is ready.
    [TestClass]
    public class WindowConstructionTests
    {
        private static T Find<T>(System.Windows.FrameworkElement window, string name) where T : class =>
            window.FindName(name) as T ?? throw new AssertFailedException($"no {name} in {window.GetType().Name}");

        private static string ConfigFile => Path.Combine(TestEnvironment.ConfigDir, "Config.json");

        private static Dictionary<string, string> Saved() =>
            (JsonNode.Parse(File.ReadAllText(ConfigFile)) as JsonObject)?
                .ToDictionary(kv => kv.Key, kv => kv.Value?.ToJsonString() ?? "null") ?? new Dictionary<string, string>();

        private static void AssertUnchanged(Dictionary<string, string> before, string what)
        {
            var after = Saved();
            var changed = before.Keys.Union(after.Keys)
                .Where(k => !before.TryGetValue(k, out var b) || !after.TryGetValue(k, out var a) || a != b)
                .Select(k => $"{k}: {(before.TryGetValue(k, out var b) ? b : "(none)")} -> {(after.TryGetValue(k, out var a) ? a : "(none)")}")
                .ToList();
            Assert.AreEqual(0, changed.Count, $"{what} changed saved settings: {string.Join("; ", changed)}");
        }

        [TestMethod]
        public void TheAppsSettings_GoToATemporaryProfile()
        {
            AppConfig.Set("Tests.Probe", 1);
            StringAssert.StartsWith(Path.GetFullPath(ConfigFile), Path.GetFullPath(Path.GetTempPath()));
            StringAssert.Contains(File.ReadAllText(ConfigFile), "Tests.Probe", "tests never read or write a real profile");
        }

        [TestMethod]
        public void Settings_KeepsASavedOff_ForBothAutoStartSettings_AndTheUsersChangesStillWrite()
        {
            RunSta(() =>
            {
                AppConfig.Set(SettingsWindow.AutoStartTranslationKey, false);
                AppConfig.Set(SettingsWindow.AutoStartFocusKey, false);
                AppConfig.Set(SettingsWindow.Intro25SeenKey, false); // a returning user who has not dismissed the 2.5 card
                AppConfig.Remove("Region");

                // Install the fake license before the Settings constructor creates file protection.
                using var license = TestProtection.UseFakeLicense();
                var w = new SettingsWindow("2.5.0", null, 1.0);
                try
                {
                    Assert.IsFalse(AppConfig.Get(SettingsWindow.AutoStartTranslationKey, true), "building the window keeps a saved off");
                    Assert.IsFalse(AppConfig.Get(SettingsWindow.AutoStartFocusKey, true), "the same for the focus setting");
                    var toggle = Find<CheckBox>(w, "AutoTranslateToggle");
                    var card = Find<CheckBox>(w, "Intro25AutoToggle");
                    var intro = Find<Border>(w, "Intro25Card");
                    Assert.AreEqual(Visibility.Collapsed, intro.Visibility, "manual start must not promise automatic translation");
                    var focus = Find<CheckBox>(w, "AutoTranslateFocusCheck");
                    Assert.AreEqual(false, toggle.IsChecked, "the switch shows the saved setting, not the XAML default");
                    Assert.AreEqual(false, card.IsChecked);
                    Assert.AreEqual(false, focus.IsChecked);

                    // Tabbing through empty boxes must not save placeholder numbers as an exact frame.
                    var boxes = new[] { "RegionX", "RegionY", "RegionWidth", "RegionHeight" }.Select(name => Find<TextBox>(w, name)).ToArray();
                    string Shown() => string.Join(",", boxes.Select(box => box.Text));
                    void Leave(TextBox box) => box.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.UIElement.LostFocusEvent));
                    Assert.AreEqual(",,,", Shown());
                    foreach (var box in boxes) Leave(box);
                    Assert.AreEqual("", AppConfig.Get("Region", ""));

                    // Typed numbers are the player's exact frame.
                    foreach (var (box, number) in boxes.Zip(new[] { "10", "20", "300", "40" })) box.Text = number;
                    Leave(boxes[3]);
                    Assert.AreEqual(("10,20,300,40", "exact"), (AppConfig.Get("Region", ""), AppConfig.Get("Region.Mode", "")));

                    // Kaption places its own frame while the player only stands in a box: leaving it changes nothing.
                    AppConfig.Set("Region", "50,60,700,80");
                    AppConfig.Set("Region.Mode", "auto");
                    Leave(boxes[0]);
                    Assert.AreEqual(("50,60,700,80", "auto"), (AppConfig.Get("Region", ""), AppConfig.Get("Region.Mode", "")), "nothing was typed");
                    Assert.AreEqual("50,60,700,80", Shown());

                    toggle.IsChecked = true;
                    Assert.IsTrue(AppConfig.Get(SettingsWindow.AutoStartTranslationKey, false));
                    Assert.AreEqual(true, card.IsChecked);
                    Assert.AreEqual(Visibility.Visible, intro.Visibility, "the explanation was missed in setup");
                    card.IsChecked = false;
                    Assert.IsFalse(AppConfig.Get(SettingsWindow.AutoStartTranslationKey, true));
                    Assert.AreEqual(false, toggle.IsChecked);
                    Assert.AreEqual(Visibility.Collapsed, intro.Visibility);
                    Assert.IsFalse(AppConfig.Get(SettingsWindow.Intro25SeenKey, false));
                    toggle.IsChecked = true;
                    Assert.AreEqual(Visibility.Visible, intro.Visibility);
                    focus.IsChecked = true;
                    Assert.IsTrue(AppConfig.Get(SettingsWindow.AutoStartFocusKey, false));

                    var before = Saved();
                    typeof(SettingsWindow).GetMethod("Intro25Ok_Click", BindingFlags.Instance | BindingFlags.NonPublic)
                        .Invoke(w, new object[] { null, null });
                    Assert.IsTrue(AppConfig.Get(SettingsWindow.Intro25SeenKey, false));
                    before[SettingsWindow.Intro25SeenKey] = "true";
                    AssertUnchanged(before, "Rozumiem");
                    toggle.IsChecked = false;
                    toggle.IsChecked = true;
                    Assert.AreEqual(Visibility.Collapsed, intro.Visibility, "a dismissed card stays dismissed");
                    toggle.IsChecked = false;
                }
                finally
                {
                    w.Close();
                    AppConfig.Remove("Region");
                    AppConfig.Remove("Region.Mode");
                }
            });
        }

        [TestMethod]
        public void Settings_DefaultsToOn_WhenNothingWasSaved_WithoutWritingIt()
        {
            RunSta(() =>
            {
                AppConfig.Remove(SettingsWindow.AutoStartTranslationKey);
                AppConfig.Remove(SettingsWindow.AutoStartFocusKey);
                using var license = TestProtection.UseFakeLicense();
                var w = new SettingsWindow("2.5.0", null, 1.0);
                try
                {
                    Assert.AreEqual(true, Find<CheckBox>(w, "AutoTranslateToggle").IsChecked);
                    Assert.AreEqual(true, Find<CheckBox>(w, "Intro25AutoToggle").IsChecked);
                    Assert.AreEqual(true, Find<CheckBox>(w, "AutoTranslateFocusCheck").IsChecked);
                    Assert.IsFalse(AppConfig.Has(SettingsWindow.AutoStartTranslationKey), "showing the default is not a choice");
                    Assert.IsFalse(AppConfig.Has(SettingsWindow.AutoStartFocusKey));
                }
                finally
                {
                    w.Close();
                }
            });
        }

        [TestMethod]
        public void Settings_BuildingTheWindow_ChangesNoSavedSetting()
        {
            RunSta(() =>
            {
                // Each unlike its control's XAML default, so a write while the XAML loads shows up here.
                AppConfig.Set(SettingsWindow.AutoStartTranslationKey, false);
                AppConfig.Set(SettingsWindow.AutoStartFocusKey, false);
                AppConfig.Set("AutoShrinkText", false);
                AppConfig.Set("FontFamily", "Consolas");
                AppConfig.Set("Size", 30);
                var before = Saved();
                using var license = TestProtection.UseFakeLicense();
                var w = new SettingsWindow("2.5.0", null, 1.0);
                try
                {
                    AssertUnchanged(before, "building Settings");
                    Assert.AreEqual(false, Find<CheckBox>(w, "AutoShrinkCheckBox").IsChecked);
                    Assert.AreEqual("Consolas", (Find<ComboBox>(w, "FontFamilyComboBox").SelectedItem as ComboBoxItem)?.Tag);
                }
                finally
                {
                    w.Close();
                }
            });
        }

        // WPF binding path typos fail silently. Compare the live controls with the saved file.
        [TestMethod]
        public void Settings_QuickTranslateCard_ShowsTheSavedValues_AndThePlayersChangesWrite()
        {
            RunSta(() =>
            {
                string[] keys = { QuickTranslateSettings.CloseModeKey, QuickTranslateSettings.SecondsKey, QuickTranslateSettings.FontSizeKey, QuickTranslateSettings.AutoGuideKey };
                AppConfig.Set(QuickTranslateSettings.AutoGuideKey, false);
                AppConfig.Set(QuickTranslateSettings.CloseModeKey, "Timed");
                AppConfig.Set(QuickTranslateSettings.SecondsKey, 30);
                AppConfig.Set(QuickTranslateSettings.FontSizeKey, 20);
                var before = Saved();
                using var license = TestProtection.UseFakeLicense();
                var w = new SettingsWindow("2.5.0", null, 1.0);
                try
                {
                    DoEvents();
                    // Only the card's own keys: a first build in a fresh profile writes a few others (What's new and so on).
                    var after = Saved();
                    foreach (string k in keys) Assert.AreEqual(before[k], after[k], $"building the window rewrote {k}");
                    var timed = Find<RadioButton>(w, "QuickTranslateModeTimed");
                    var manual = Find<RadioButton>(w, "QuickTranslateModeManual");
                    var secondsRow = Find<System.Windows.FrameworkElement>(w, "QuickTranslateSecondsRow");
                    var countdown = Find<System.Windows.FrameworkElement>(w, "QuickTranslatePreviewTimer");
                    var seconds = Find<Slider>(w, "QuickTranslateSecondsSlider");
                    var font = Find<Slider>(w, "QuickTranslateFontSlider");
                    var autoGuide = Find<CheckBox>(w, "QuickTranslateAutoGuide");
                    Assert.AreEqual(false, autoGuide.IsChecked);
                    autoGuide.IsChecked = true;
                    Assert.AreEqual(true, timed.IsChecked);
                    Assert.AreEqual(false, Find<RadioButton>(w, "QuickTranslateModeAuto").IsChecked);
                    Assert.AreEqual(System.Windows.Visibility.Visible, secondsRow.Visibility);
                    Assert.AreEqual(System.Windows.Visibility.Visible, countdown.Visibility);
                    Assert.AreEqual(30, seconds.Value);
                    Assert.AreEqual(20, font.Value);

                    manual.IsChecked = true;
                    DoEvents();
                    Assert.AreEqual(false, timed.IsChecked);
                    Assert.AreEqual("\"Manual\"", Saved()[QuickTranslateSettings.CloseModeKey], "the mode is saved by its name");
                    Assert.AreEqual(System.Windows.Visibility.Collapsed, secondsRow.Visibility);
                    Assert.AreEqual(System.Windows.Visibility.Collapsed, countdown.Visibility);

                    font.Value = 24;
                    seconds.Value = 45;
                    DoEvents();
                    AppConfig.FlushPending();
                    Assert.AreEqual("24", Saved()[QuickTranslateSettings.FontSizeKey], "a whole number, as before");
                    Assert.AreEqual("45", Saved()[QuickTranslateSettings.SecondsKey]);
                    var next = QuickTranslateSettings.Load();
                    Assert.IsTrue(next.AutoGuide);
                    Assert.AreEqual((QuickTranslateCloseMode.Manual, 45, 24), (next.CloseMode, next.Seconds, next.FontSize));
                }
                finally
                {
                    w.Close();
                    foreach (string k in keys) AppConfig.Remove(k);
                }
            });
        }

        [TestMethod]
        public void Setup_ShowsASavedOff_AndItsSkipBoxWritesTheSameSetting()
        {
            RunSta(() =>
            {
                AppConfig.Set(SettingsWindow.AutoStartTranslationKey, false);
                var before = Saved();
                var w = new OnboardingWindow(null, OnboardingMode.Rerun);
                try
                {
                    AssertUnchanged(before, "building the setup");
                    var skip = Find<CheckBox>(w, "SkipAutoStartCheck");
                    Assert.AreEqual(true, skip.IsChecked, "the setup shows the saved off as \"don't start by itself\"");

                    // Leaving the Gra step commits the box: unticked turns auto-start on, ticked turns it off.
                    var leave = typeof(OnboardingWindow).GetMethod("LeaveStep", BindingFlags.Instance | BindingFlags.NonPublic);
                    skip.IsChecked = false;
                    leave.Invoke(w, new object[] { OnboardingStep.Game });
                    Assert.IsTrue(AppConfig.Get(SettingsWindow.AutoStartTranslationKey, false));
                    skip.IsChecked = true;
                    leave.Invoke(w, new object[] { OnboardingStep.Game });
                    Assert.IsFalse(AppConfig.Get(SettingsWindow.AutoStartTranslationKey, true));
                }
                finally
                {
                    w.Close();
                }
            });
        }

        [TestMethod]
        public void Looks_KinoMovesTheSubtitle_AndAnotherLookPutsItBack()
        {
            RunSta(() =>
            {
                foreach (string k in new[] { "Size", "SubtitleBgOpacity", "Overlay.Outline", "Overlay.LetterSpacing", "Overlay.Font", "FontFamily",
                             SettingsWindow.PadBeforeCinemaKey })
                    AppConfig.Remove(k);
                AppConfig.Set("Pad", new[] { -187, -318 });
                using var license = TestProtection.UseFakeLicense();
                var w = new SettingsWindow("2.5.0", null, 1.0);
                try
                {
                    Assert.AreEqual(false, Find<RadioButton>(w, "PresetCinema").IsChecked, "building the page picks nothing");
                    Find<RadioButton>(w, "PresetCinema").IsChecked = true;
                    var kino = GI_Subtitles.Services.Rendering.OverlayStyle.FromConfig();
                    Assert.AreEqual(GI_Subtitles.Services.Rendering.OverlayPreset.Cinema, kino.MatchingPreset());
                    Assert.AreEqual(0, kino.PadHorizontal, "Kino centres the subtitle");
                    Assert.AreNotEqual(-187, kino.PadVertical, "and moves it down to the dialogue");
                    Assert.AreEqual(26, (int)Find<Slider>(w, "FontSizeSlider").Value, "the size slider follows the look");

                    Find<RadioButton>(w, "PresetClassic").IsChecked = true;
                    var back = GI_Subtitles.Services.Rendering.OverlayStyle.FromConfig();
                    Assert.AreEqual(GI_Subtitles.Services.Rendering.OverlayPreset.Classic, back.MatchingPreset());
                    Assert.AreEqual((-187, -318), (back.PadVertical, back.PadHorizontal), "the position from before Kino comes back");
                    Assert.IsFalse(AppConfig.Has(SettingsWindow.PadBeforeCinemaKey));
                }
                finally
                {
                    w.Close();
                    AppConfig.Remove("Pad");
                    foreach (string k in new[] { "Size", "SubtitleBgOpacity", "Overlay.Outline", "Overlay.LetterSpacing" }) AppConfig.Remove(k);
                }
            });
        }

        // Tray and toast links can still use IDs from earlier navigation layouts.
        [TestMethod]
        public void Settings_AnIdOfAClosedSection_OpensItsPageAndTheSection()
        {
            RunSta(() =>
            {
                using var license = TestProtection.UseFakeLicense();
                var w = new SettingsWindow("2.5.0", null, 1.0);
                try
                {
                    var tabs = Find<System.Windows.Controls.TabControl>(w, "NavTabs");
                    foreach (var (id, page, section) in new[]
                    {
                        ("Translations", SettingsNavigation.Game, "PacksSection"),
                        ("Logs", SettingsNavigation.Help, "LogCard"),
                        ("General", SettingsNavigation.Game, "GameAdvancedExpander"),
                    })
                    {
                        w.SelectTabByTag(SettingsNavigation.Home);
                        var part = Find<System.Windows.Controls.Expander>(w, section);
                        part.IsExpanded = false;
                        w.SelectTabByTag(id);
                        DoEvents();
                        Assert.AreEqual(page, ((System.Windows.Controls.TabItem)tabs.SelectedItem).Tag, id);
                        Assert.IsTrue(part.IsExpanded, $"{id}: {section} stayed closed");
                    }

                    var chat = new PlayerChatView();
                    w.TavernHost.Child = chat;
                    w.SelectTabByTag("Chat");
                    DoEvents();
                    Assert.AreEqual(SettingsNavigation.Tavern, ((TabItem)tabs.SelectedItem).Tag);
                    Assert.IsTrue(chat.CloseMenu(), "The saved Chat link must open Tavern settings.");
                }
                finally { w.Close(); }
            });
        }

        // Read the screen only when no UID is saved. Forgetting it must leave other settings intact.
        [TestMethod]
        public void Settings_BuildCardTile_OpensTheMaker_AndForgetUidClearsWhatItKept()
        {
            RunSta(() =>
            {
                string game = AppConfig.Has("Game") ? AppConfig.Get<string>("Game", null) : null;
                string lang = AppConfig.Has("UILang") ? AppConfig.Get<string>("UILang", null) : null;
                GI_Subtitles.Services.Cards.BuildCardMemory.ForgetAll();
                AppConfig.Set("Game", "Genshin");
                AppConfig.Set("UILang", "pl-PL");
                using var license = TestProtection.UseFakeLicense();
                var w = new SettingsWindow("2.5.0", null, 1.0);
                try
                {
                    var opened = new List<string>();
                    string onScreen = null;
                    int reads = 0;
                    w.OpenUrl = opened.Add;
                    w.ReadUidFromScreen = g => { reads++; return BuildCardTests.OnScreen(onScreen); };
                    var tile = Find<StartShortcuts>(w, "GameShortcuts").BuildCard;
                    var note = Find<TextBlock>(w, "BuildCardNote");
                    var forget = Find<Button>(w, "BuildCardForgetButton");
                    void Click(Button b)
                    {
                        b.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, b));
                        DoEvents();
                    }
                    Assert.IsFalse(forget.IsEnabled, "nothing to forget yet");

                    Click(tile);
                    Assert.AreEqual("https://kaption.one/pl/moj-build/?game=genshin", opened.Last());
                    Assert.AreEqual(System.Windows.Visibility.Visible, note.Visibility);
                    Assert.IsFalse(string.IsNullOrWhiteSpace(note.Text));
                    Assert.IsFalse(AppConfig.Has("BuildCard.Uid.Genshin"));

                    onScreen = "735366201";
                    Click(tile);
                    Assert.AreEqual("https://kaption.one/pl/moj-build/?game=genshin&uid=735366201", opened.Last());
                    StringAssert.Contains(note.Text, "735366201");
                    Assert.AreEqual("735366201", AppConfig.Get<string>("BuildCard.Uid.Genshin", null));
                    Assert.AreEqual(2, reads);

                    AppConfig.Set("UILang", "en-US");
                    Click(tile);
                    Assert.AreEqual("https://kaption.one/my-build/?game=genshin&uid=735366201", opened.Last());
                    Assert.AreEqual(2, reads, "no second read");
                    Assert.IsTrue(forget.IsEnabled);
                    StringAssert.Contains(Find<TextBlock>(w, "BuildCardMemoryText").Text, "735366201");

                    var before = Saved();
                    Click(forget);
                    before.Remove("BuildCard.Uid.Genshin");
                    AssertUnchanged(before, "Zapomnij UID");
                    Assert.IsFalse(forget.IsEnabled);
                    Click(tile);
                    Assert.AreEqual(3, reads);
                }
                finally
                {
                    w.Close();
                    GI_Subtitles.Services.Cards.BuildCardMemory.ForgetAll();
                    if (game == null) AppConfig.Remove("Game"); else AppConfig.Set("Game", game);
                    if (lang == null) AppConfig.Remove("UILang"); else AppConfig.Set("UILang", lang);
                }
            });
        }

        // Mask the subtitle panel and Ctrl+Q popup. Allow 3 s while translating and 1.5 s otherwise.
        [TestMethod]
        public void Settings_BuildCardRead_MasksTheOverlay_WaitsLongerWhileTranslating_AndSaysWhy()
        {
            RunSta(() =>
            {
                string game = AppConfig.Has("Game") ? AppConfig.Get<string>("Game", null) : null;
                string lang = AppConfig.Has("UILang") ? AppConfig.Get<string>("UILang", null) : null;
                GI_Subtitles.Services.Cards.BuildCardMemory.ForgetAll();
                AppConfig.Set("Game", "Genshin");
                AppConfig.Set("UILang", "pl-PL");
                using var license = TestProtection.UseFakeLicense();
                var w = new SettingsWindow("2.5.0", null, 1.0);
                try
                {
                    var opened = new List<string>();
                    var asked = new List<(string Game, IReadOnlyList<System.Drawing.Rectangle> Exclude, System.TimeSpan Budget)>();
                    var answer = new GI_Subtitles.Services.Cards.UidReadResult(null, GI_Subtitles.Services.Cards.UidReadOutcome.NotFound,
                        GI_Subtitles.Services.Cards.UidCorner.None, System.TimeSpan.FromMilliseconds(30));
                    bool translating = true;
                    var panel = new System.Drawing.Rectangle(980, 1032, 900, 48);
                    var popup = new System.Drawing.Rectangle(1400, 300, 520, 160);
                    w.OpenUrl = opened.Add;
                    w.IsOcrRunning = () => translating;
                    w.OverlayScreenAreas = () => new[] { panel, popup };
                    w.ReadGameScreen = (g, reader, exclude, budget) =>
                    {
                        lock (asked) asked.Add((g, exclude, budget));
                        return answer;
                    };
                    var tile = Find<StartShortcuts>(w, "GameShortcuts").BuildCard;
                    var note = Find<TextBlock>(w, "BuildCardNote");
                    void Click()
                    {
                        int before = opened.Count;
                        tile.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, tile));
                        CharacterOverviewRenderTests.Pump(() => opened.Count > before);
                        Assert.AreEqual(before + 1, opened.Count, "the page opened");
                    }
                    // This host lacks application dictionaries, so lookup returns the English fallback.
                    string Line(GI_Subtitles.Services.Cards.UidReadOutcome outcome, string gameId) => SettingsWindow.BuildCardLine(
                        new GI_Subtitles.Services.Cards.BuildCardTarget("", null, GI_Subtitles.Services.Cards.UidSource.None, outcome),
                        gameId, false, (k, f) => System.Windows.Application.Current?.TryFindResource(k) as string ?? f);

                    Click();
                    Assert.AreEqual(1, asked.Count);
                    Assert.AreEqual("Genshin", asked[0].Game);
                    Assert.AreEqual(System.TimeSpan.FromSeconds(3), asked[0].Budget, "3 s while translating");
                    CollectionAssert.Contains(asked[0].Exclude.ToList(), panel, "the subtitle panel is blacked out");
                    CollectionAssert.Contains(asked[0].Exclude.ToList(), popup, "the Ctrl+Q popup too");
                    Assert.AreEqual(Line(GI_Subtitles.Services.Cards.UidReadOutcome.NotFound, "Genshin"), note.Text, "Genshin: the plain line");

                    translating = false;
                    Click();
                    Assert.AreEqual(System.TimeSpan.FromSeconds(1.5), asked[1].Budget, "1.5 s when idle");

                    answer = answer with { Outcome = GI_Subtitles.Services.Cards.UidReadOutcome.NoReader };
                    Click();
                    Assert.AreEqual(SettingsWindow.EngineStatus.Loading, w.Engine);
                    Assert.AreEqual(Line(GI_Subtitles.Services.Cards.UidReadOutcome.NoReader, "Genshin"), note.Text);
                    Assert.AreNotEqual(Line(GI_Subtitles.Services.Cards.UidReadOutcome.NotFound, "Genshin"), note.Text, "loading has its own line");

                    // Star Rail shows the UID in its menu: the plain line says where.
                    AppConfig.Set("Game", "StarRail");
                    answer = answer with { Outcome = GI_Subtitles.Services.Cards.UidReadOutcome.NotFound };
                    Click();
                    Assert.AreEqual("StarRail", asked.Last().Game);
                    Assert.AreEqual(Line(GI_Subtitles.Services.Cards.UidReadOutcome.NotFound, "StarRail"), note.Text);
                    string plain = Line(GI_Subtitles.Services.Cards.UidReadOutcome.NotFound, "Genshin");
                    Assert.IsTrue(note.Text.StartsWith(plain) && note.Text.Length > plain.Length, "the plain line and where the menu shows the UID");

                    answer = new GI_Subtitles.Services.Cards.UidReadResult("809162009", GI_Subtitles.Services.Cards.UidReadOutcome.Read,
                        GI_Subtitles.Services.Cards.UidCorner.BottomLeft, System.TimeSpan.FromMilliseconds(30));
                    Click();
                    Assert.AreEqual("https://kaption.one/pl/moj-build/?game=starrail&uid=809162009", opened.Last());
                    StringAssert.Contains(note.Text, "809162009");
                }
                finally
                {
                    w.Close();
                    GI_Subtitles.Services.Cards.BuildCardMemory.ForgetAll();
                    if (game == null) AppConfig.Remove("Game"); else AppConfig.Set("Game", game);
                    if (lang == null) AppConfig.Remove("UILang"); else AppConfig.Set("UILang", lang);
                }
            });
        }

        // Large Windows text halves the available width. Stack buttons below the reason translation cannot start.
        [TestMethod]
        public void Settings_NarrowCard_OldGameName_AndUnreadMessages_StayReadable()
        {
            RunSta(() =>
            {
                string game = AppConfig.Get<string>("Game", null);
                AppConfig.Set("Game", "Zenless");
                using var license = TestProtection.UseFakeLicense();
                var w = new SettingsWindow("2.9.3", null, 1.0);
                try
                {
                    w.SyncTranslationPickerState();
                    var tiles = Find<Panel>(w, "StartGameTiles").Children.OfType<Button>();
                    Assert.AreEqual("ZZZ", tiles.Single(Tile.GetIsChosen).Tag);

                    w.ShowTavernUnread(3);
                    Assert.AreEqual("3", NavRail.GetBadge(Find<TabItem>(w, "MoreTab")));
                    Assert.AreEqual(Visibility.Visible, Find<Border>(w, "BarChatUnread").Visibility);
                    w.ShowTavernUnread(0);
                    Assert.IsNull(NavRail.GetBadge(Find<TabItem>(w, "MoreTab")));

                    var content = (FrameworkElement)w.Content;
                    var actions = Find<StackPanel>(w, "StateCardActions");
                    var words = Find<StackPanel>(w, "StateCardText");
                    Find<TextBlock>(w, "StateCardDetail").Text = string.Join(" ", Enumerable.Repeat("Windows blokuje część Kaption.", 12));
                    Find<TextBlock>(w, "StateCardDetail").Visibility = Visibility.Visible;
                    Layout(content, 1180, 900);
                    Assert.AreEqual(0, Grid.GetRow(actions));
                    Layout(content, 640, 700);
                    Assert.AreEqual(1, Grid.GetRow(actions));
                    var card = Find<Border>(w, "StateCard");
                    Assert.IsTrue(words.ActualWidth > card.ActualWidth * 0.7, $"room for the words: {words.ActualWidth} of {card.ActualWidth}");
                    Assert.IsTrue(card.ActualHeight >= words.ActualHeight + actions.ActualHeight, "the card grows with them");
                }
                finally
                {
                    w.Close();
                    if (game == null) AppConfig.Remove("Game"); else AppConfig.Set("Game", game);
                }
            });
        }

        [TestMethod]
        public void Overlay_BuildingTheWindow_ChangesNoSavedSetting()
        {
            RunSta(() =>
            {
                AppConfig.Set(SettingsWindow.AutoStartTranslationKey, false);
                var before = Saved();
                var w = new MainWindow();
                try
                {
                    AssertUnchanged(before, "building the overlay");
                }
                finally
                {
                    w.Close();
                }
            });
        }
    }
}
