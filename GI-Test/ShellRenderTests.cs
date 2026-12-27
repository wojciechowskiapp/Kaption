using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GI_Subtitles.Core.Input;
using GI_Subtitles.Core.Logging;
using GI_Subtitles.Models;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;
using Border = System.Windows.Controls.Border;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    /// <summary>
    /// The Settings shell with realistic data, filled through the same static code the window runs (state card,
    /// state chip, region preview). Writes review PNGs to %TEMP%\kaption-render\shell-*.png and the screenshots the
    /// website guides use to %TEMP%\kaption-w15\guides\ (1280×800, 100 %).
    /// </summary>
    [TestClass]
    public class ShellRenderTests
    {
        public static string GuidesDir => Path.Combine(Path.GetTempPath(), "kaption-w15", "guides");
        private const double GuideWidth = 1280, GuideHeight = 800;

        public enum Scene
        {
            Stopped, Translating, WaitingForGame, Downloading, Updated25, OnHold, AreaAutoSet, AreaAutoFailed, AreaAdjusted, AreaTooBig, AreaHeld, GameSwitch,
            // The first-session check: why no line shows, and the first line a new install shows.
            CheckFullScreen, CheckNoMatch, CheckNoDialogue, FirstLine,
            // The first pack did not arrive: no Polish subtitles for the game.
            PackMissing,
            // Another supported game runs than the chosen one; and subtitles set to words only.
            OtherGame, WordsOnly,
            // The server ended the sign-in, or this PC's date keeps it from answering.
            SignedOut, WrongClock,
        }

        [TestMethod]
        public void RendersTheStartPageInEveryState()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in WindowRenderTests.Palettes)
                foreach (string lang in new[] { "pl-PL", "en-US" })
                foreach (Scene scene in Enum.GetValues(typeof(Scene)))
                {
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", lang, out var window, palette);
                    Fill(host, window, scene, lang);
                    Select(window, SettingsNavigation.Home);
                    Layout(host, GuideWidth, GuideHeight);
                    string name = $"start-{SceneSlug(scene)}-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png";
                    written.Add(SaveTo(GuidesDir, Snapshot(host), name));
                    written.Add(Save(Snapshot(host), "shell-" + name));
                    written.Add(SaveReview(Snapshot(host), "start/" + name));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        /// <summary>
        /// The status bar speaks to players: the reader chip is GPU or CPU and the subtitles chip says ready or loading,
        /// never a model name ("PP-OCRv6") or an entry count ("Słownik 536 737"). The new Start states carry their text.
        /// </summary>
        [TestMethod]
        public void StatusChips_AndNewStartStates_SpeakToPlayers()
        {
            RunSta(() =>
            {
                foreach (string lang in new[] { "pl-PL", "en-US" })
                foreach (Scene scene in Enum.GetValues(typeof(Scene)))
                {
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", lang, out var window, "Dark");
                    Fill(host, window, scene, lang);
                    foreach (string chip in new[] { "DashEngineStatus", "DashDictStatus" })
                    {
                        string text = ((TextBlock)window.FindName(chip)).Text ?? string.Empty;
                        string what = $"{lang} {scene} {chip}: \"{text}\"";
                        Assert.IsFalse(string.IsNullOrWhiteSpace(text), what + " is empty");
                        Assert.IsFalse(System.Text.RegularExpressions.Regex.IsMatch(text, @"\bOCR\b|\d"), what + " names a model or a count");
                    }
                    string detail = ((TextBlock)window.FindName("StateCardDetail")).Text;
                    string action = ((Button)window.FindName("DashToggleOcrButton")).Content as string;
                    switch (scene)
                    {
                        case Scene.AreaAutoSet:
                            Assert.IsFalse(string.IsNullOrEmpty(detail), $"{lang}: the card says the area was set by itself");
                            break;
                        case Scene.AreaAdjusted:
                            Assert.IsFalse(string.IsNullOrEmpty(detail), $"{lang}: the card says Kaption widened the frame");
                            Assert.AreEqual(Visibility.Visible, ((FrameworkElement)window.FindName("StateCardNoteActions")).Visibility,
                                $"{lang}: with two answers");
                            Assert.AreEqual(host.TryFindResource("shell_Region_KeepWidened") as string, ((Button)window.FindName("StateCardNoteFirst")).Content as string);
                            Assert.AreEqual(host.TryFindResource("shell_Region_KeepExact") as string, ((Button)window.FindName("StateCardNoteSecond")).Content as string,
                                $"{lang}: the way back to the frame as drawn");
                            break;
                        case Scene.AreaTooBig:
                            Assert.AreEqual(host.TryFindResource("shell_Region_UseGameFrame") as string, ((Button)window.FindName("StateCardNoteFirst")).Content as string);
                            Assert.AreEqual(host.TryFindResource("shell_Region_KeepMine") as string, ((Button)window.FindName("StateCardNoteSecond")).Content as string);
                            break;
                        case Scene.AreaHeld:
                            Assert.AreEqual(host.TryFindResource("shell_Card_AreaHeldSmall") as string, detail, $"{lang}: the card says why nothing is read");
                            break;
                        case Scene.AreaAutoFailed:
                            Assert.IsFalse(string.IsNullOrEmpty(detail), $"{lang}: a failed try is said, never a silent closed gate");
                            Assert.IsFalse(string.IsNullOrEmpty(action), $"{lang}: the picker is one click away");
                            break;
                        case Scene.CheckFullScreen:
                        case Scene.CheckNoMatch:
                        case Scene.CheckNoDialogue:
                        {
                            Assert.IsFalse(string.IsNullOrEmpty(detail), $"{lang} {scene}: the card says why no line shows");
                            Assert.IsFalse(string.IsNullOrEmpty(action), $"{lang} {scene}: with one fix");
                            Assert.AreNotEqual(host.TryFindResource("shell_Action_Stop") as string, action, $"{lang} {scene}: the action is the fix");
                            string title = ((TextBlock)window.FindName("StateCardTitle")).Text;
                            Assert.IsFalse(System.Text.RegularExpressions.Regex.IsMatch(title + " " + detail, @"\bOCR\b"), $"{lang} {scene}: no jargon");
                            string second = ((Button)window.FindName("DashChangeTranslationButton")).Content as string;
                            if (scene != Scene.CheckNoDialogue)
                                Assert.AreEqual(host.TryFindResource("shell_Action_CheckArea") as string, second, $"{lang} {scene}: the area is the second fix");
                            else
                                Assert.AreEqual(host.TryFindResource("shell_Action_ChangeGame") as string, second);
                            break;
                        }
                        case Scene.PackMissing:
                            StringAssert.StartsWith(detail ?? string.Empty, host.TryFindResource("Sync_Status_Failed") as string,
                                $"{lang}: the card says why the download left nothing, before what to do");
                            break;
                        case Scene.SignedOut:   // with another game running and words only: signing in comes first, alone
                            Assert.AreEqual(host.TryFindResource("shell_Blocked_Action_Session") as string, action, $"{lang}: the way back in");
                            Assert.AreEqual(Visibility.Collapsed, ((FrameworkElement)window.FindName("StateCardWordsNote")).Visibility, $"{lang}: nothing shows words now");
                            break;
                        case Scene.FirstLine:
                            Assert.IsFalse(string.IsNullOrEmpty(detail), $"{lang}: the card says the subtitles are showing");
                            Assert.AreEqual(host.TryFindResource("shell_Action_Stop") as string, action, $"{lang}: translation runs, Stop stays");
                            break;
                        case Scene.GameSwitch:
                            Assert.AreEqual(host.TryFindResource("Dash_EngineFailed_Restart") as string, action, $"{lang}: the card offers the restart");
                            StringAssert.Contains(detail ?? string.Empty, "Genshin Impact", $"{lang}: the card says whose subtitles are still loaded and why it waits");
                            break;
                    }
                }
            });
        }

        [TestMethod]
        public void RendersTheStartHero_ForEveryGame()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in WindowRenderTests.Palettes)
                foreach (var (game, name, accentKey) in new[] { ("Genshin", "Genshin Impact", "GameGenshinBrush"),
                             ("StarRail", "Honkai: Star Rail", "GameStarRailBrush"), ("ZZZ", "Zenless Zone Zero", "GameZzzBrush") })
                {
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", "pl-PL", out var window, palette);
                    Fill(host, window, Scene.Stopped, "pl-PL");
                    ((ImageBrush)window.FindName("StateCardArt")).ImageSource = Art(game);
                    ((TextBlock)window.FindName("StateCardSpeaker")).Text = name;
                    var accent = host.TryFindResource(accentKey) as Brush;
                    ((TextBlock)window.FindName("StateCardSpeaker")).Foreground = accent;
                    ((Border)window.FindName("StateCardAccent")).Background = accent;
                    SettingsWindow.ApplyAtmosphereTo(window.FindName, game, k => host.TryFindResource(k));
                    Assert.IsNotNull(((Border)window.FindName("StateCardGlow")).Background, $"{game} has its glow");
                    NavRail.UseGameAccent((TabControl)window.FindName("NavTabs"), game);
                    Select(window, SettingsNavigation.Home);
                    Layout(host, GuideWidth, GuideHeight);
                    written.Add(SaveReview(Snapshot(host), $"start/hero-{game.ToLowerInvariant()}-{palette.ToLowerInvariant()}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        /// <summary>
        /// The hero's text against the game's art as drawn: the band is rendered with the text hidden, and the brightest
        /// 5 % of the backdrop behind each text decides its contrast (WCAG ratio). Every text on the band keeps 4.5:1, the
        /// state line included, on every game's art, with and without the detail line.
        /// </summary>
        [TestMethod]
        public void StartHero_TextKeepsItsContrast_OnEveryGamesArt()
        {
            var report = new List<string>();
            RunSta(() =>
            {
                foreach (Scene scene in new[] { Scene.Stopped, Scene.WaitingForGame })
                foreach (var (game, accentKey) in new[] { ("Genshin", "GameGenshinBrush"), ("StarRail", "GameStarRailBrush"), ("ZZZ", "GameZzzBrush") })
                {
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", "pl-PL", out var window, "Dark");
                    Fill(host, window, scene, "pl-PL");
                    ((ImageBrush)window.FindName("StateCardArt")).ImageSource = Art(game);
                    var speaker = (TextBlock)window.FindName("StateCardSpeaker");
                    speaker.Foreground = host.TryFindResource(accentKey) as Brush;
                    SettingsWindow.ApplyAtmosphereTo(window.FindName, game, k => host.TryFindResource(k));
                    Select(window, SettingsNavigation.Home);

                    var change = (Button)window.FindName("DashChangeTranslationButton");
                    var texts = new List<(string Name, FrameworkElement Box, Color Fg)>
                    {
                        ("speaker", speaker, Fg(speaker.Foreground)),
                        ("state line", (TextBlock)window.FindName("StateCardTitle"), Fg(((TextBlock)window.FindName("StateCardTitle")).Foreground)),
                        ("pair", (TextBlock)window.FindName("DashActiveTranslationText"), Fg(((TextBlock)window.FindName("DashActiveTranslationText")).Foreground)),
                        ("Zmień grę", change, Fg(change.Foreground)),
                    };
                    var detail = (TextBlock)window.FindName("StateCardDetail");
                    if (detail.Visibility == Visibility.Visible) texts.Add(("detail", detail, Fg(detail.Foreground)));

                    Layout(host, GuideWidth, GuideHeight);
                    foreach (var t in texts) t.Box.Opacity = 0;
                    Layout(host, GuideWidth, GuideHeight);
                    var backdrop = Snapshot(host);
                    foreach (var t in texts)
                    {
                        Rect box = InkBox(t.Box, host);
                        double bg = BrightestLuminance(backdrop, box, 0.95);
                        double ratio = ContrastRatio(RelativeLuminance(t.Fg), bg);
                        report.Add($"{game,-8} {scene,-14} {t.Name,-10} {ratio,5:0.0}:1");
                        Assert.IsTrue(ratio >= 4.5, $"{game} {scene}: \"{t.Name}\" has {ratio:0.0}:1 against the art (needs 4.5:1)");
                    }
                }
            });
            foreach (string line in report) Console.WriteLine(line);
        }

        /// <summary>
        /// Start fills the window in every state: when the content is shorter than the page, the tiles stretch and
        /// "Zaawansowane" ends at the bottom margin; when it is taller, the page scrolls and nothing is squeezed.
        /// </summary>
        [TestMethod]
        public void StartPage_FillsTheWindow_InEveryState()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in WindowRenderTests.Palettes)
                foreach (Scene scene in Enum.GetValues(typeof(Scene)))
                foreach (double height in new[] { GuideHeight, 1000.0, 640.0 })
                {
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", "pl-PL", out var window, palette);
                    Fill(host, window, scene, "pl-PL");
                    Select(window, SettingsNavigation.Home);
                    Layout(host, GuideWidth, height);
                    var scroller = (ScrollViewer)window.FindName("StartScroller");
                    var layout = (Grid)window.FindName("StartLayout");
                    var advanced = (Expander)window.FindName("HomeAdvancedExpander");
                    var packs = (Border)window.FindName("PacksTile");
                    var keys = (Border)window.FindName("HotkeysTile");
                    double bottom = advanced.TransformToAncestor(scroller).Transform(new Point(0, advanced.ActualHeight)).Y;
                    string what = $"{scene} at {height:0} ({palette})";
                    if (scroller.ExtentHeight <= scroller.ViewportHeight + 0.5)
                        Assert.AreEqual(scroller.ViewportHeight - layout.Margin.Bottom, bottom, 1.0, $"{what}: Zaawansowane sits on the bottom edge");
                    else
                        Assert.IsTrue(packs.ActualHeight >= packs.DesiredSize.Height - 0.5, $"{what}: a taller page scrolls instead of squeezing the tiles");
                    Assert.AreEqual(packs.ActualHeight, keys.ActualHeight, 0.5, $"{what}: both tiles share the row's height");
                    if (palette == "Dark" && scene is Scene.Stopped or Scene.WaitingForGame || height == GuideHeight)
                        written.Add(SaveReview(Snapshot(host), $"start/fill-{SceneSlug(scene)}-{height:0}-{palette.ToLowerInvariant()}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        [TestMethod]
        public void RendersEveryRailPageWithData()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in WindowRenderTests.Palettes)
                foreach (string lang in new[] { "pl-PL", "en-US" })
                {
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", lang, out var window, palette);
                    Fill(host, window, Scene.Stopped, lang);
                    foreach (string page in SettingsNavigation.Pages)
                    {
                        if (page == SettingsNavigation.Characters) continue; // W8's page; its own tests render it
                        Select(window, page);
                        Layout(host, GuideWidth, GuideHeight);
                        string name = $"page-{page.ToLowerInvariant()}-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png";
                        written.Add(SaveTo(GuidesDir, Snapshot(host), name));
                        written.Add(SaveReview(Snapshot(host), "pages/" + name));
                        if (lang == "pl-PL") written.Add(Save(Snapshot(host, 1.25), "shell-" + name.Replace(".png", "@125.png")));
                    }
                    // Advanced mode: every disclosure open (what power users see).
                    foreach (string n in new[] { "HomeAdvancedExpander", "GameAdvancedExpander", "LookAdvancedExpander", "HotkeysAdvancedExpander", "HelpAdvancedExpander" })
                        ((Expander)window.FindName(n)).IsExpanded = true;
                    foreach (string page in new[] { SettingsNavigation.Game, SettingsNavigation.Look, SettingsNavigation.Help })
                    {
                        Select(window, page);
                        Layout(host, GuideWidth, 1900);
                        string advanced = $"advanced-{page.ToLowerInvariant()}-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png";
                        written.Add(Save(Snapshot(host), "shell-" + advanced));
                        written.Add(SaveReview(Snapshot(host), "pages/" + advanced));
                    }
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        [TestMethod]
        public void RendersTheLookPage_InEveryLookGameAndWidth()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in WindowRenderTests.Palettes)
                foreach (string lang in new[] { "pl-PL", "en-US" })
                {
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", lang, out var window, palette);
                    Fill(host, window, Scene.Stopped, lang);
                    Select(window, SettingsNavigation.Look);
                    string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                    var preview = (SubtitlePreview)window.FindName("LookPreview");
                    foreach (OverlayPreset preset in Enum.GetValues(typeof(OverlayPreset)))
                    {
                        var look = OverlayStyle.Default.WithPreset(preset, preset == OverlayPreset.Cinema
                            ? GI_Subtitles.Services.Rendering.SubtitleCard.ReferenceHeight(OverlayStyle.PresetValues(preset)) + 10 : 0);
                        ApplyLook(window, look, "Genshin", LookFixture, L);
                        Layout(host, GuideWidth, GuideHeight + 200);
                        string name = $"look-{preset.ToString().ToLowerInvariant()}-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png";
                        written.Add(SaveReview(Snapshot(host), "look/" + name));
                        if (preset == OverlayPreset.Classic)
                        {
                            Layout(host, GuideWidth, GuideHeight);
                            written.Add(SaveTo(GuidesDir, Snapshot(host), $"page-appearance-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png"));
                        }
                    }
                    if (lang != "pl-PL") continue;

                    // To scale: a 22 px subtitle on a 2560 px monitor is small in the frame, where the app puts it.
                    ApplyLook(window, OverlayStyle.Default, "Genshin", LookFixture, L);
                    Layout(host, GuideWidth, GuideHeight + 200);
                    double s = preview.FrameScale;
                    Assert.AreEqual(SubtitlePreview.FrameWidth / 2048, s, 0.001, "the frame is the monitor, 640 px wide");
                    Assert.AreEqual(360, preview.Height, 1, "with the monitor's aspect");
                    var card = preview.Card;
                    var rect = LookGeometry.PanelRect(LookFixture, -140, 0, card.DesiredSize,
                        GI_Subtitles.Services.Rendering.SubtitleCard.ReferenceHeight(OverlayStyle.Default) + 10);
                    Assert.AreEqual(rect.Width * s, preview.PanelInFrame.Width, 0.5, "the panel is its real size times the frame's scale");
                    Assert.AreEqual((rect.Y - LookFixture.Frame.Y) * s, preview.PanelInFrame.Y, 0.5, "and where the app places it");

                    foreach (string game in new[] { "StarRail", "ZZZ" })
                    {
                        ApplyLook(window, OverlayStyle.Default, game, LookFixture, L);
                        Layout(host, GuideWidth, GuideHeight + 200);
                        written.Add(SaveReview(Snapshot(host), $"look/look-game-{game.ToLowerInvariant()}-pl-{palette.ToLowerInvariant()}.png"));
                    }
                    // The owner's own setup: dialogue area 341,1062 1842×368 on 2560×1440 at 125 %, size 20, offsets -187 / -318,
                    // and the old "Segoe UI" read as the new default face.
                    var owner = OverlayStyle.Default with { Size = 20, PadVertical = -187, PadHorizontal = -318 };
                    ApplyLook(window, owner, "Genshin", OwnerFixture, L);
                    Layout(host, GuideWidth, GuideHeight + 200);
                    written.Add(SaveReview(Snapshot(host), $"look/look-owner-setup-pl-{palette.ToLowerInvariant()}.png"));
                    // The game open in a 1600×900 window: the frame is that window.
                    ApplyLook(window, OverlayStyle.Default, "Genshin", GameWindowFixture, L);
                    Layout(host, GuideWidth, GuideHeight + 200);
                    written.Add(SaveReview(Snapshot(host), $"look/look-game-window-pl-{palette.ToLowerInvariant()}.png"));
                    Assert.AreEqual(SubtitlePreview.FrameWidth / GameWindowFixture.Frame.Width, preview.FrameScale, 0.001, "the frame is the game window");
                    // An ultrawide monitor: the frame keeps its aspect.
                    ApplyLook(window, OverlayStyle.Default, "Genshin", UltrawideFixture, L);
                    Layout(host, GuideWidth, GuideHeight + 200);
                    written.Add(SaveReview(Snapshot(host), $"look/look-ultrawide-pl-{palette.ToLowerInvariant()}.png"));
                    Assert.AreEqual(Math.Round(640 * 1440.0 / 3440), preview.Height, 1);
                    // The narrow window: the looks in a row under the miniature.
                    ApplyLook(window, OverlayStyle.Default, "Genshin", LookFixture, L);
                    Layout(host, 980, 1300);
                    written.Add(SaveReview(Snapshot(host), $"look/look-narrow-pl-{palette.ToLowerInvariant()}.png"));
                    Assert.IsTrue(((SubtitleTrueSize)window.FindName("LookTrueSize")).Card.ActualWidth > 300, "the 1:1 strip shows the panel at its size");
                    Assert.AreEqual(true, ((System.Windows.Controls.RadioButton)window.FindName("PresetClassic")).IsChecked, "the default look is Klasyczny");
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        /// <summary>
        /// The recordings card on the look page: the switch and its honest line for each state the app can be in, and
        /// the mark switch with the mark in the preview. Both languages, both palettes, at the page's two widths.
        /// </summary>
        [TestMethod]
        public void RendersTheRecordingsCard_InEveryState()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in WindowRenderTests.Palettes)
                foreach (string lang in new[] { "pl-PL", "en-US" })
                {
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", lang, out var window, palette);
                    Fill(host, window, Scene.Stopped, lang);
                    Select(window, SettingsNavigation.Look);
                    string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                    var toggle = (CheckBox)window.FindName("ShowInRecordingsToggle");
                    var status = (TextBlock)window.FindName("RecordingStatusText");
                    var card = (FrameworkElement)((FrameworkElement)toggle.Parent).Parent;
                    foreach (var (state, show, mark) in new[]
                    {
                        (GI_Subtitles.Services.Capture.CaptureStatus.Shown, true, true),
                        (GI_Subtitles.Services.Capture.CaptureStatus.Hidden, false, false),
                        (GI_Subtitles.Services.Capture.CaptureStatus.ShownWindowsRefused, false, false),
                    })
                    foreach (double width in new[] { GuideWidth, 980.0 })
                    {
                        ApplyLook(window, OverlayStyle.Default with { Mark = mark }, "Genshin", LookFixture, L);
                        SettingsWindow.ApplyRecordingTo(window.FindName, show, state, L);
                        Layout(host, width, 1500);
                        Assert.AreEqual(show, toggle.IsChecked, $"{state}: the switch follows the setting");
                        Assert.AreEqual(SettingsWindow.RecordingStatusLine(state, L), status.Text, $"{state}: the line under the switch");
                        Assert.AreEqual(mark, ((CheckBox)window.FindName("KaptionMarkToggle")).IsChecked, "the mark switch follows the look");
                        Assert.IsTrue(status.ActualHeight > 0 && status.ActualWidth <= card.ActualWidth, $"{state} {lang} {width}: the line fits its card");
                        var at = card.TranslatePoint(new Point(0, 0), host);
                        var shot = Snapshot(host);
                        var crop = new CroppedBitmap(shot, new Int32Rect((int)at.X, (int)at.Y,
                            (int)Math.Min(card.ActualWidth, shot.PixelWidth - at.X), (int)Math.Min(card.ActualHeight, shot.PixelHeight - at.Y)));
                        written.Add(SaveReview(crop, $"look/recording-{state.ToString().ToLowerInvariant()}-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}-{width:0}.png"));
                        if (mark && width == GuideWidth)
                            written.Add(SaveReview(shot, $"look/look-with-mark-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png"));
                    }
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        /// <summary>The frame card on Game and subtitles for every way the frame is kept: who keeps it is said in a sentence.</summary>
        [TestMethod]
        public void RendersTheFrameCard_ForEveryWayTheFrameIsKept()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in WindowRenderTests.Palettes)
                foreach (string lang in new[] { "pl-PL", "en-US" })
                {
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", lang, out var window, palette);
                    Fill(host, window, Scene.Stopped, lang);
                    Select(window, SettingsNavigation.Game);
                    string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                    var card = (FrameworkElement)window.FindName("RegionCard");
                    var modeLine = (System.Windows.Controls.TextBlock)window.FindName("RegionModeText");
                    var hint = (System.Windows.Controls.TextBlock)window.FindName("RegionExactHint");
                    foreach (var (name, mode, widened) in new[]
                    {
                        ("automatic", GI_Subtitles.Services.Detection.DialogueAreaMode.Auto, false),
                        ("hint", GI_Subtitles.Services.Detection.DialogueAreaMode.Hand, false),
                        ("widened", GI_Subtitles.Services.Detection.DialogueAreaMode.Hand, true),
                        ("exact", GI_Subtitles.Services.Detection.DialogueAreaMode.Exact, false),
                    })
                    {
                        SettingsWindow.ApplyFrameModeTo(window.FindName, mode, saved: true, widened, L);
                        Layout(host, GuideWidth, 1900);
                        Assert.IsFalse(string.IsNullOrEmpty(modeLine.Text), $"{lang} {name}: the card says who keeps the frame");
                        Assert.AreEqual(mode != GI_Subtitles.Services.Detection.DialogueAreaMode.Auto,
                            ((FrameworkElement)window.FindName("RegionExactPanel")).Visibility == Visibility.Visible, $"{lang} {name}: the choice is for a frame the player drew");
                        if (widened)
                            Assert.AreEqual(L("shell_Region_KeepExact_Hint_Widened", ""), hint.Text, $"{lang}: the checkbox says it brings the smaller drawing back");
                        var at = card.TranslatePoint(new Point(0, 0), host);
                        var shot = Snapshot(host);
                        var crop = new CroppedBitmap(shot, new Int32Rect((int)at.X, (int)at.Y,
                            (int)Math.Min(card.ActualWidth, shot.PixelWidth - at.X), (int)Math.Min(card.ActualHeight, shot.PixelHeight - at.Y)));
                        written.Add(SaveReview(crop, $"start/frame-card-{name}-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png"));
                    }
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        /// <summary>The page as the app fills it, plus the sliders (code-behind keeps them in step in the app).</summary>
        private static void ApplyLook(Window window, OverlayStyle look, string game, LookScene scene, Func<string, string, string> L)
        {
            SettingsWindow.ApplyLookTo(window.FindName, look, game, scene, -140, 900, Art(game), L);
            ((Slider)window.FindName("FontSizeSlider")).Value = look.Size;
            ((Slider)window.FindName("PadVerticalSlider")).Value = look.PadVertical ?? -140;
            ((Slider)window.FindName("PadHorizontalSlider")).Value = look.PadHorizontal;
        }

        /// <summary>A 2560×1440 monitor at 125 % with a centred Genshin dialogue area, in DIPs.</summary>
        internal static readonly LookScene LookFixture = new(new Rect(0, 0, 2048, 1152), new Rect(0, 0, 2048, 1152),
            new Rect(246, 922, 1556, 150), "Monitor 1 · 2560×1440", false);
        internal static readonly LookScene OwnerFixture = new(new Rect(0, 0, 2048, 1152), new Rect(0, 0, 2048, 1152),
            new Rect(341 / 1.25, 1062 / 1.25, 1842 / 1.25, 368 / 1.25), "Monitor 2 · 2560×1440", false);
        internal static readonly LookScene GameWindowFixture = new(new Rect(384, 216, 1280, 720), new Rect(0, 0, 2048, 1152),
            new Rect(512, 744, 1024, 112), "Okno gry · 1600×900", true);
        internal static readonly LookScene UltrawideFixture = new(new Rect(0, 0, 3440, 1440), new Rect(0, 0, 3440, 1440),
            new Rect(860, 1150, 1720, 190), "Monitor 1 · 3440×1440", false);

        internal static ImageSource Art(string game)
        {
            string path = Path.Combine(RepoRoot(), "GI-Subtitles", "Assets", "Ambience", AmbienceArt.ForGame(game) + ".jpg");
            return File.Exists(path) ? AmbienceArt.LoadFile(path) : null;
        }

        [TestMethod]
        public void RendersTheDialogsWithContent()
        {
            var written = new List<string>();
            string art = Path.Combine(RepoRoot(), "GI-Subtitles", "Assets", "Ambience", AmbienceArt.Welcome + ".jpg");
            RunSta(() =>
            {
                foreach (string palette in WindowRenderTests.Palettes)
                {
                    foreach (string lang in new[] { "pl-PL", "en-US" })
                    foreach (var (view, w, h) in new[] { ("Views/LoginWindow.xaml", 480.0, 560.0), ("Views/EulaAcceptanceWindow.xaml", 560.0, 620.0) })
                    {
                        var host = LoadLooseWindow(view, lang, out var window, palette);
                        if (File.Exists(art)) ((Image)window.FindName("Backdrop")).Source = AmbienceArt.LoadFile(art);
                        if (view.Contains("Eula"))
                        {
                            // The constructor's inline texts, as the app sets them.
                            EulaAcceptanceWindow.ApplyInlineText(window.FindName, (k, f) => host.TryFindResource(k) as string ?? f);
                            string consent = string.Concat(new[] { "RunLegalPrefix", "RunLegalAction", "RunLegalSuffix" }
                                .Select(n => ((System.Windows.Documents.Run)window.FindName(n)).Text));
                            StringAssert.StartsWith(consent, lang == "pl-PL" ? "Klikając Akceptuję i kontynuuj, akceptujesz" : "By clicking Accept & continue, you agree",
                                "the consent line is one sentence in the window's language");
                        }
                        Layout(host, w, h);
                        string name = Path.GetFileNameWithoutExtension(view);
                        string tag = lang.Substring(0, 2);
                        written.Add(Save(Snapshot(host), $"shell-{name}-{tag}-{palette.ToLowerInvariant()}.png"));
                        if (lang == "pl-PL") written.Add(Save(Snapshot(host, 1.25), $"shell-{name}-{tag}-{palette.ToLowerInvariant()}@125.png"));
                        written.Add(SaveReview(Snapshot(host), $"dialogs/{name}-{tag}-{palette.ToLowerInvariant()}.png"));
                    }

                    // A real gate message: the game-not-found confirm, Polish copy from the dictionaries.
                    var dlgHost = LoadLooseWindow("Views/ModernDialog.xaml", "pl-PL", out var dlg, palette);
                    string L(string k) => dlgHost.TryFindResource(k) as string ?? k;
                    ((TextBlock)dlg.FindName("TitleText")).Text = L("Dialog_GameNotFound_Title");
                    ((TextBlock)dlg.FindName("BodyText")).Text = L("Dialog_GameNotFound_Body");
                    var details = (TextBlock)dlg.FindName("DetailsText");
                    details.Text = L("Dialog_GameNotFound_Details");
                    details.Visibility = Visibility.Visible;
                    ((Button)dlg.FindName("PrimaryButton")).Content = L("Dialog_GameNotFound_Primary");
                    var secondary = (Button)dlg.FindName("SecondaryButton");
                    secondary.Content = L("Dialog_GameNotFound_Secondary");
                    secondary.Visibility = Visibility.Visible;
                    ((Border)dlg.FindName("AccentStrip")).SetResourceReference(Border.BackgroundProperty, "WarnBrush");
                    ((Border)dlg.FindName("IconBubble")).SetResourceReference(Border.BackgroundProperty, "WarnLightBrush");
                    var icon = (System.Windows.Shapes.Path)dlg.FindName("IconPath");
                    icon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "WarnBrush");
                    icon.Data = Geometry.Parse("M12 2L1 21h22L12 2zm1 14h-2v-2h2v2zm0-4h-2V8h2v4z");
                    dlgHost.Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x2F, 0x3B));
                    Layout(dlgHost, 492);
                    written.Add(Save(Snapshot(dlgHost), $"shell-ModernDialog-pl-{palette.ToLowerInvariant()}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        /// <summary>
        /// "Karta buildu" as a player meets it, in both palettes and languages: the tile in Start's Skróty, the same tile
        /// with the quiet line after a read that found no UID, Start › Zaawansowane with a remembered UID and "Zapomnij UID",
        /// and the Characters tab with the header button and its line. Review renders under build-card/.
        /// </summary>
        [TestMethod]
        public void RendersTheBuildCardEntries()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in WindowRenderTests.Palettes)
                foreach (string lang in new[] { "pl-PL", "en-US" })
                {
                    string tag = $"{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}";
                    var culture = new CultureInfo(lang);
                    var host = LoadLooseWindow("Views/SettingsWindow.xaml", lang, out var window, palette);
                    string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                    Fill(host, window, Scene.Stopped, lang);
                    Select(window, SettingsNavigation.Home);
                    var tile = (Button)window.FindName("BuildCardTile");
                    var note = (TextBlock)window.FindName("BuildCardNote");
                    Layout(host, GuideWidth, GuideHeight);
                    Assert.IsTrue(tile.ActualHeight >= 44, $"the tile is a 44 px target ({tile.ActualHeight:0})");
                    Assert.AreEqual(Visibility.Collapsed, note.Visibility, "no line before a click");
                    var keys = (Border)window.FindName("HotkeysTile");
                    Assert.IsTrue(tile.TransformToAncestor(keys).Transform(new Point(0, 0)).Y > 0, "inside the Skróty tile");
                    written.Add(SaveReview(Snapshot(host), $"build-card/start-{tag}.png"));

                    // No UID on the game screen: one quiet line under the tile, no dialog.
                    note.Text = L("card_Uid_NotRead", "");
                    note.Visibility = Visibility.Visible;
                    Layout(host, GuideWidth, GuideHeight);
                    written.Add(SaveReview(Snapshot(host), $"build-card/start-not-read-{tag}.png"));

                    // Start › Zaawansowane with a UID kept for Genshin and the small action that forgets it, filled the way the
                    // app fills it on expanding (the technical details, then the build card's row). The page is laid out at its
                    // final size first: a resize in the same pass as the expansion leaves this harness's grid row stale.
                    Layout(host, GuideWidth, 1240);
                    var advanced = (Expander)window.FindName("HomeAdvancedExpander");
                    advanced.IsExpanded = true;
                    ((TextBlock)window.FindName("HomeAdvancedDetails")).Text =
                        "Reader: DmlExecutionProvider · PP-OCRv6 Small · GPU on · NVIDIA GeForce RTX 5070 Ti\n" +
                        "Index: 536,737 entries · dictionary 536,737\nPack genshin/pl: 7.1.0-r8 (fv_01a19a16439b)";
                    SettingsWindow.ApplyBuildCardMemoryTo(window.FindName, new[] { ("Genshin", "735366201") }, L, culture);
                    Layout(host, GuideWidth, 1240);
                    var forget = (Button)window.FindName("BuildCardForgetButton");
                    Assert.IsTrue(forget.IsEnabled, "something to forget");
                    Assert.IsTrue(forget.ActualHeight >= 36 && advanced.ActualHeight > 100, $"the row shows ({advanced.ActualHeight:0} px)");
                    StringAssert.Contains(((TextBlock)window.FindName("BuildCardMemoryText")).Text, "Genshin Impact 735366201");
                    written.Add(SaveReview(Snapshot(host), $"build-card/start-advanced-{tag}.png"));

                    // The Characters tab: the header's button next to the kaption.one one, and its line.
                    var page = CharactersTabWithBuildCard(palette, lang, out var pageHost);
                    Layout(pageHost, GuideWidth - 120, GuideHeight - 120);
                    var overview = (ContentControl)page.FindName("OverviewHost");
                    var view = (CharacterOverviewView)overview.Content;
                    var button = (Button)view.FindName("BuildCardButton");
                    var site = (Button)view.FindName("SitePageButton");
                    Assert.AreEqual(Visibility.Visible, button.Visibility);
                    Assert.AreEqual(site.ActualHeight, button.ActualHeight, 0.5, "the two header buttons share a height");
                    written.Add(SaveReview(Snapshot(pageHost), $"build-card/characters-{tag}.png"));
                    view.ShowBuildCardNote(L("card_Uid_NotRead", ""));
                    Layout(pageHost, GuideWidth - 120, GuideHeight - 120);
                    written.Add(SaveReview(Snapshot(pageHost), $"build-card/characters-not-read-{tag}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        /// <summary>The Characters tab as Settings hosts it, on a two-character fixture, with a build card that does nothing.</summary>
        private static CharactersPage CharactersTabWithBuildCard(string palette, string lang, out Border host)
        {
            var catalog = GI_Subtitles.Services.Characters.CharacterCatalog.Load(
                new MemoryStream(System.Text.Encoding.UTF8.GetBytes(CharacterCatalogTests.MinimalJson)), "starrail");
            var page = new CharactersPage
            {
                GameSource = () => "StarRail", PackSource = () => null, PackReady = () => true, FetchImages = false,
                BuildCardSource = _ => System.Threading.Tasks.Task.CompletedTask,
            };
            host = new Border { Padding = new Thickness(20, 16, 20, 12), UseLayoutRounding = true };
            host.Resources.MergedDictionaries.Add(Dictionary($"Themes/Palette.{palette}.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary("Resources/ModernStyles.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary("Themes/Tokens.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary("Themes/Shell.xaml"));
            foreach (var d in Strings(lang)) host.Resources.MergedDictionaries.Add(d);
            host.SetResourceReference(Border.BackgroundProperty, "BgBrush");
            host.Child = page;
            page.UsePalette(palette == "Dark");
            var load = page.LoadAsync("StarRail", _ => System.Threading.Tasks.Task.FromResult(catalog));
            CharacterOverviewRenderTests.Pump(() => load.IsCompleted);
            var overview = (ContentControl)page.FindName("OverviewHost");
            CharacterOverviewRenderTests.Pump(() => overview.Content is CharacterOverviewView);
            return page;
        }

        // ── fixture ─────────────────────────────────────────────────────────

        internal static string SceneSlug(Scene s) => s switch
        {
            Scene.Translating => "tlumacze",
            Scene.WaitingForGame => "czekam-na-gre",
            Scene.Downloading => "pobieram",
            Scene.Updated25 => "nowosc-25",
            Scene.OnHold => "wstrzymany",
            Scene.AreaAutoSet => "obszar-sam",
            Scene.AreaAutoFailed => "obszar-nie-wyszlo",
            Scene.AreaAdjusted => "obszar-poszerzony",
            Scene.AreaTooBig => "obszar-za-duzy",
            Scene.AreaHeld => "okno-za-male",
            Scene.GameSwitch => "zmiana-gry",
            Scene.CheckFullScreen => "pelny-ekran",
            Scene.CheckNoMatch => "brak-kwestii",
            Scene.CheckNoDialogue => "brak-dialogu",
            Scene.FirstLine => "pierwsza-kwestia",
            Scene.PackMissing => "brak-napisow",
            Scene.OtherGame => "inna-gra",
            Scene.WordsOnly => "same-slowka",
            Scene.SignedOut => "wylogowano",
            Scene.WrongClock => "zla-data",
            _ => "zatrzymano",
        };

        private static void Select(Window window, string page)
        {
            var tabs = (TabControl)window.FindName("NavTabs");
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().First(t => (string)t.Tag == page);
        }

        /// <summary>Fills the loose Settings XAML like the running app would on a Genshin PC.</summary>
        internal static void Fill(Border host, Window window, Scene scene, string lang)
        {
            string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
            var culture = new CultureInfo(lang);
            object Find(string n) => window.FindName(n);
            string repo = RepoRoot();

            string version = RenderFixtures.PreviewVersion;
            ((TitleBar)Find("WindowTitleBar")).Subtitle = version;
            ((Button)Find("VersionChip")).Content = version;

            // State card: Genshin, its hub art, the scene's state.
            var art = Path.Combine(repo, "GI-Subtitles", "Assets", "Ambience", "genshin.jpg");
            if (File.Exists(art)) ((ImageBrush)Find("StateCardArt")).ImageSource = AmbienceArt.LoadFile(art);
            ((TextBlock)Find("StateCardSpeaker")).Text = "Genshin Impact";
            SettingsWindow.ApplyAtmosphereTo(Find, "Genshin", k => host.TryFindResource(k));
            NavRail.UseGameAccent((TabControl)Find("NavTabs"), "Genshin"); // the rail's indicator in the game's colour, as the app does
            ((TextBlock)Find("DashActiveTranslationText")).Text = "English → Polski";
            var inputs = scene switch
            {
                Scene.Translating => new StartCardInputs { Translating = true, LinesThisSession = 37, Reader = ReaderState.Ready, PackOnDisk = true },
                Scene.WaitingForGame or Scene.Updated25 => new StartCardInputs { WaitingForGame = true, Reader = ReaderState.Ready, PackOnDisk = true, GameName = "Genshin Impact" },
                // A 2.4 upgrader with auto-start on who never saw the display-mode tip.
                Scene.OnHold => new StartCardInputs { WaitingForGame = true, Reader = ReaderState.Ready, PackOnDisk = true, GameName = "Genshin Impact",
                    AutoStartBlockedBy = GI_Subtitles.Services.Automation.StartGate.DisplayModeTip },
                Scene.Downloading => new StartCardInputs { Downloading = true, DownloadFraction = 0.42, DownloadBytesTotal = 100_663_296, Reader = ReaderState.Loading },
                // Set up before the game was launched: the area filled by itself, or the try did not work.
                Scene.AreaAutoSet => new StartCardInputs { Translating = true, LinesThisSession = 3, Reader = ReaderState.Ready, PackOnDisk = true,
                    RegionAutoFill = RegionAutoFillNote.Set },
                Scene.AreaAutoFailed => new StartCardInputs { Reader = ReaderState.Ready, PackOnDisk = true, GameName = "Genshin Impact",
                    AutoStartBlockedBy = GI_Subtitles.Services.Automation.StartGate.Region, RegionAutoFill = RegionAutoFillNote.Failed },
                // A drawing that cut the dialogue, widened by Kaption: the note and the way back to the drawing.
                Scene.AreaAdjusted => new StartCardInputs { Translating = true, LinesThisSession = 3, Reader = ReaderState.Ready, PackOnDisk = true,
                    RegionAutoFill = RegionAutoFillNote.Adjusted },
                // A drawing far bigger than the dialogue: the warning and its two answers.
                Scene.AreaTooBig => new StartCardInputs { Reader = ReaderState.Ready, PackOnDisk = true, RegionAutoFill = RegionAutoFillNote.TooBig },
                // Translating in a game window too small for its dialogue: reads wait, and the card says so.
                Scene.AreaHeld => new StartCardInputs { Translating = true, Reader = ReaderState.Ready, PackOnDisk = true, AreaAutomatic = true,
                    AreaHold = GI_Subtitles.Services.Detection.AreaHold.TooSmall },
                // Star Rail picked, "Later" chosen: Genshin's data stays loaded until the restart.
                Scene.GameSwitch => new StartCardInputs { Reader = ReaderState.Ready, PackOnDisk = true, GameName = "Honkai: Star Rail", GameSwitchPending = true,
                    LoadedGameName = "Genshin Impact" },
                // Translating with no line on screen: the session check's three sentences, then a new install's first line.
                Scene.CheckFullScreen => new StartCardInputs { Translating = true, Reader = ReaderState.Ready, PackOnDisk = true, SessionCheck = SessionCheckKind.FullScreen },
                Scene.CheckNoMatch => new StartCardInputs { Translating = true, Reader = ReaderState.Ready, PackOnDisk = true, SessionCheck = SessionCheckKind.NoMatch },
                Scene.CheckNoDialogue => new StartCardInputs { Translating = true, Reader = ReaderState.Ready, PackOnDisk = true, SessionCheck = SessionCheckKind.NoDialogue },
                Scene.FirstLine => new StartCardInputs { Translating = true, LinesThisSession = 1, Reader = ReaderState.Ready, PackOnDisk = true, FirstLineShown = true },
                Scene.PackMissing => new StartCardInputs { PackMissing = true, Reader = ReaderState.Ready, GameName = "Genshin Impact",
                    PackSyncStatus = GI_Subtitles.Services.Translation.DictionarySyncStatus.Failed },
                Scene.OtherGame => new StartCardInputs { WaitingForGame = true, Reader = ReaderState.Ready, PackOnDisk = true, GameName = "Genshin Impact",
                    OtherRunningGame = "Honkai: Star Rail" },
                Scene.WordsOnly => new StartCardInputs { Translating = true, LinesThisSession = 37, Reader = ReaderState.Ready, PackOnDisk = true, WordsOnly = true },
                // Signed out goes before the other running game, and the words-only line stays away with it.
                Scene.SignedOut => new StartCardInputs { Reader = ReaderState.Ready, PackOnDisk = true, Session = SessionProblem.SignedOut, GameName = "Genshin Impact",
                    OtherRunningGame = "Honkai: Star Rail", WordsOnly = true },
                Scene.WrongClock => new StartCardInputs { Reader = ReaderState.Ready, PackOnDisk = true, Session = SessionProblem.WrongClock },
                _ => new StartCardInputs { Reader = ReaderState.Ready, PackOnDisk = true },
            };
            var state = StartCardModel.Compute(inputs);
            SettingsWindow.ApplyStartCardTo(Find, state, inputs, L, culture);
            SettingsWindow.ApplyStateChipTo(Find, state, L);
            if (scene == Scene.Downloading) ((TextBlock)Find("DashEngineStatus")).Text = L("shell_Chip_ReaderStarting", "");
            // The subtitles chip says ready or loading; the line count lives in the Advanced-mode tooltip only.
            ((TextBlock)Find("DashDictStatus")).Text = EngineLabels.SubtitlesChip(loaded: scene is not (Scene.Downloading or Scene.PackMissing),
                packMissing: scene == Scene.PackMissing, packComing: false, L);

            // The Ctrl+Q card on Subtitle style, through its view model as the app binds it: a fresh install's values.
            ((FrameworkElement)Find("QuickTranslateCard")).DataContext = new QuickTranslateCardViewModel(new MemorySettingsStore());

            // Packs, reader, shortcuts: one row per live game (RenderFixtures), the reader and keys from a real install.
            Brush B(string key) => host.TryFindResource(key) as Brush;
            ((ItemsControl)Find("PacksCardList")).ItemsSource = RenderFixtures.PackRows(host, culture, downloadingLast: scene == Scene.Downloading);
            ((UIElement)Find("PacksCardList")).Visibility = Visibility.Visible;
            ((UIElement)Find("PacksCardSkeleton")).Visibility = Visibility.Collapsed;
            // The reader is a status-bar chip: "GPU", the card's product name in its tooltip, the model in Zaawansowane.
            if (scene != Scene.Downloading)
            {
                ((TextBlock)Find("DashEngineStatus")).Text = EngineLabels.Chip(true, L);
                ((FrameworkElement)Find("EngineChip")).ToolTip = string.Format(culture, L("shell_Chip_Gpu_Tip", "{0}"),
                    EngineLabels.ProductName("NVIDIA GeForce RTX 5070 Ti (vendor 0x10DE, device 0x2C05, 15997 MB dedicated)"));
            }
            var adapterLine = (TextBlock)Find("OcrGpuAdapterText");
            adapterLine.Text = string.Format(culture, L("start_Diag_Adapter_Format", "{0}"),
                "NVIDIA GeForce RTX 5070 Ti (vendor 0x10DE, device 0x2C05, 15997 MB dedicated)");
            adapterLine.Visibility = Visibility.Visible;
            // The Start tile: the same four as the hint card and setup, with the default keys.
            var defaultKeys = GI_Subtitles.Core.Input.HotkeySettingsManager.GetDefaultSettings().Hotkeys;
            ((ItemsControl)Find("HotkeysCardList")).ItemsSource = SettingsWindow.CardHotkeyIds.Select(id => new SettingsWindow.HotkeyCardRow
            {
                Label = L($"shell_Hotkey_Short_{id}", ""),
                Keys = GI_Subtitles.Core.Input.HotkeySettingsManager.Describe(defaultKeys.First(k => k.Id == id)).Split('+'),
            }).ToArray();
            // A returning user's first start of 2.5: what changed, with the switch.
            ((UIElement)Find("Intro25Card")).Visibility = scene == Scene.Updated25 ? Visibility.Visible : Visibility.Collapsed;
            Assert.IsTrue(SettingsWindow.ApplyWhatsNewTo(Find, LatestNote, seenReleaseId: null, now: LatestNote.PublishedAt.AddDays(1), L, culture, B),
                    "a release note from yesterday shows the card");

            // Game page: pills, packs list, the dialogue area on a real Genshin frame.
            var genshinPill = GamePicker<Button>(Find, "GamePills", "Genshin");
            genshinPill.Style = host.TryFindResource("ModernButton") as Style ?? genshinPill.Style;
            ((Button)Find("InputPillEN")).Style = host.TryFindResource("ModernButton") as Style ?? ((Button)Find("InputPillEN")).Style;
            TranslationPackInfo.Lookup = key => host.TryFindResource(key);
            var packs = RenderFixtures.PackList();
            var view = new ListCollectionView(packs);
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(TranslationPackInfo.GameDisplayName)));
            ((ListView)Find("TranslationsList")).ItemsSource = view;
            ((UIElement)Find("TranslationsLoading")).Visibility = Visibility.Collapsed;
            string frame = RenderFixtures.DialogueScene();
            if (frame != null)
            {
                var shot = new BitmapImage(new Uri(frame));
                var region = new System.Drawing.Rectangle(160, 955, 1650, 255);
                var area = SettingsWindow.PreviewArea(region, new System.Drawing.Rectangle(0, 0, shot.PixelWidth, shot.PixelHeight));
                var crop = new CroppedBitmap(shot, new Int32Rect(area.X, area.Y, area.Width, area.Height));
                ((Image)Find("RegionPreviewImage")).Source = SettingsWindow.ComposeRegionPreview(crop,
                    new Rect(region.X - area.X, region.Y - area.Y, region.Width, region.Height), B("GameGenshinBrush"));
                ((UIElement)Find("RegionPreviewEmpty")).Visibility = Visibility.Collapsed;
            }
            ((TextBlock)Find("RegionMonitorText")).Text = string.Format(culture, L("shell_Region_Monitor_Format", ""), 1, 2560, 1440);
            ((TextBlock)Find("DashRegionInfo")).Text = string.Format(culture, L("shell_Region_Set_Format", ""), 1650, 255, 160, 955);

            // Wygląd napisów: the saved look (defaults here), the game's art and its dialogue area.
            SettingsWindow.ApplyLookTo(Find, OverlayStyle.Default, "Genshin", LookFixture, -140, 900, Art("Genshin"), L);
            // Recordings: the switch off on a Windows that cannot hide the overlay (Windows 10 22H2).
            SettingsWindow.ApplyRecordingTo(Find, false, GI_Subtitles.Services.Capture.CaptureStatus.ShownWindowsRefused, L);

            // Shortcuts page: the real defaults and descriptions.
            var hotkeys = new List<HotkeyViewModel>();
            foreach (var h in GI_Subtitles.Core.Input.HotkeySettingsManager.GetDefaultSettings().Hotkeys)
                hotkeys.Add(new HotkeyViewModel { Id = h.Id, IsCtrl = h.IsCtrl, IsShift = h.IsShift, SelectedKey = h.SelectedKey,
                    IsAdvanced = SettingsWindow.IsRarelyUsedHotkey(h.Id),
                    Description = L($"Hotkey_{h.Id}_Description", h.Id.ToString()), InfoText = L($"Hotkey_{h.Id}_Info", "") });
            ((ListView)Find("hotkeyListView")).ItemsSource = hotkeys.Where(h => !h.IsAdvanced).ToList();
            ((ListView)Find("hotkeyListViewAdvanced")).ItemsSource = hotkeys.Where(h => h.IsAdvanced).ToList();
            ((UIElement)Find("HotkeysSkeleton")).Visibility = Visibility.Collapsed;

            // Help page: a few log lines from a real session.
            var t0 = new DateTime(2026, 11, 2, 21, 14, 3, 120);
            ((ListView)Find("LogListView")).ItemsSource = new[]
            {
                new LogEntry(t0, "INFO", "OCR engine loaded successfully — model: PP-OCRv6 Small, provider: DmlExecutionProvider, GPU active: True"),
                new LogEntry(t0.AddSeconds(1.4), "INFO", "Matcher loaded from cache: 536,737 entries in 1,182 ms"),
                new LogEntry(t0.AddSeconds(9.9), "INFO", "Pacing: OcrIntervalMs=100 (profile), StabilityWindowFrames=5 (profile)"),
                new LogEntry(t0.AddSeconds(31.2), "WARN", "Hotkey Ctrl+Shift+D (id 9003) could not be registered; another application may own it."),
                new LogEntry(t0.AddSeconds(64.0), "INFO", "Translated: \"Commissions? ...Oh, I know\" → \"Zlecenia? ...Och, wiem\""),
            };
        }

        /// <summary>The newest note on api.kaption.one/api/app/release-notes when the screenshots were made (2026-11-19): Star Rail 4.7.0-r3.</summary>
        internal static readonly ReleaseNote LatestNote = new()
        {
            ReleaseId = "rel_01a1caea00ca31ae31bdae", Slug = "starrail-4-7-r3", Game = "starrail", GameVersion = "4.7", Kind = "revision", NewLines = 3,
            PublishedAt = DateTimeOffset.FromUnixTimeSeconds(1794466858),
        };

        private static string SaveTo(string dir, BitmapSource bitmap, string name)
        {
            AssertNotBlank(bitmap, name);
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, name);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var fs = File.Create(path)) encoder.Save(fs);
            return path;
        }

    }
}
