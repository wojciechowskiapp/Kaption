using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    [TestClass]
    public class SetupSampleLineTests
    {
        [TestMethod]
        public void APlayerCannotMistakeTheExampleForADesktopAreaToCorrect()
        {
            RunSta(() =>
            {
                var game = GameRegistry.Current.Listed.First(g => GameRegistry.SampleLine(g.GameId) != null);
                ExpanderTop("Dark", "pl-PL", game.GameId, RegionPane.Sample, out var host, out var window);
                var manual = (Expander)window.FindName("ManualExpander");
                int ActionsInView(string key) => Descendants<Button>(host).Count(b =>
                    Equals(b.Content, host.FindResource(key)) && b.Visibility == Visibility.Visible && b.ActualHeight > 0);
                Assert.AreEqual(0, ActionsInView("onb_Region_Fix"), "No desktop picker beside a sample");
                Assert.AreEqual(0, ActionsInView("onb_Game_CheckAgain"), "No need to launch the game");
                manual.IsExpanded = true;
                Layout(host, 1000, 720);
                Assert.AreEqual(1, ActionsInView("onb_Region_Fix"), "Still available if automatic detection misses the game");
                Assert.AreEqual(1, ActionsInView("onb_Game_CheckAgain"));
                OnboardingWindow.ShowDetection(window.FindName, MarkState.Done);
                OnboardingWindow.ShowRegionPane(window.FindName, RegionPane.Live, game.GameId, OverlayStyle.Default,
                    (key, fallback) => host.TryFindResource(key) as string ?? fallback);
                Layout(host, 1000, 720);
                Assert.AreEqual(1, ActionsInView("onb_Region_Fix"), "Exactly one way to adjust a real preview");
                Assert.AreEqual(1, ActionsInView("onb_Game_CheckAgain"));
            });
        }

        [TestMethod]
        [DataRow(false, false, false, false, true, RegionPane.Sample, DisplayName = "first run, game closed, no frame yet")]
        [DataRow(true, false, false, true, true, RegionPane.Sample, DisplayName = "a frame kept from before, game closed: no picture of the desktop")]
        [DataRow(true, true, false, false, true, RegionPane.Sample, DisplayName = "game found, frame set, capture still running")]
        [DataRow(true, true, false, true, true, RegionPane.Live, DisplayName = "game found, frame set and captured: the live frame")]
        [DataRow(true, false, true, true, true, RegionPane.Live, DisplayName = "drawn by hand just now, game not detected: the drawing")]
        [DataRow(false, true, false, false, true, RegionPane.Sample, DisplayName = "game found, no frame (automatic detection failed)")]
        [DataRow(false, false, false, false, false, RegionPane.Empty, DisplayName = "a game without a sample keeps the empty text")]
        public void PreviewPane_ShowsTheSampleUntilTheGameIsOnScreen(bool frameSet, bool running, bool drawn, bool captured, bool hasSample, RegionPane expected)
        {
            Assert.AreEqual(expected, OnboardingFlow.PreviewPane(frameSet, running, drawn, captured, hasSample));
        }

        [TestMethod]
        [DataRow(false, true, false, false, false, DisplayName = "no frame: nothing to capture")]
        [DataRow(true, true, false, true, true, DisplayName = "the picked game runs: the picture stays current")]
        [DataRow(true, false, true, false, true, DisplayName = "a frame just drawn for this game: captured once")]
        [DataRow(true, false, true, true, false, DisplayName = "and not again: a return to the step keeps that picture")]
        [DataRow(true, false, false, false, false, DisplayName = "drawn for another game, or a kept frame with the game closed: never")]
        public void ShouldCapture_OnlyWhileThePickedGameIsOnScreen(bool frameSet, bool running, bool drawnHere, bool capturedHere, bool expected)
        {
            Assert.AreEqual(expected, OnboardingFlow.ShouldCapture(frameSet, running, drawnHere, capturedHere));
        }

        // Reset scale on game changes so a new sample fits like a fresh frame.
        [TestMethod]
        public void SwitchingGames_FitsLikeAFreshFrame_AndNamesThePicture()
        {
            RunSta(() =>
            {
                var games = GameRegistry.Current.Listed.Where(g => GameRegistry.SampleLine(g.GameId) != null).Select(g => g.GameId).ToList();
                var reused = new SampleLineFrame { Width = 206, Height = 115 };
                foreach (string game in games.Concat(games.AsEnumerable().Reverse()))
                {
                    reused.Game = game;
                    Settle(reused);
                    var fresh = new SampleLineFrame { Width = 206, Height = 115, Game = game };
                    Settle(fresh);
                    Assert.AreEqual(fresh.CardScale, reused.CardScale, 1e-9, $"{game}: after a switch");
                    var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(reused);
                    var sample = GameRegistry.SampleLine(game);
                    StringAssert.Contains(peer.GetName(), sample.Pl, game);
                    StringAssert.Contains(peer.GetName(), sample.En, game);
                    Assert.AreEqual(System.Windows.Automation.Peers.AutomationControlType.Image, peer.GetAutomationControlType());
                }
            });
        }

        private static void Settle(FrameworkElement frame)
        {
            frame.Measure(new Size(206, 115));
            frame.Arrange(new Rect(0, 0, 206, 115));
            frame.UpdateLayout();
        }

        [TestMethod]
        public void EveryLiveGame_HasARealSampleLine()
        {
            var live = GameRegistry.Current.Listed.Where(g => g.Status == GameManifest.StatusLive).ToList();
            Assert.IsTrue(live.Count >= 5, "the embedded manifests load");
            foreach (GameManifest game in live)
            {
                var sample = GameRegistry.SampleLine(game.GameId);
                Assert.IsNotNull(sample, $"{game.Id}: desktop.sample with a speaker, an English and a Polish line");
                Assert.IsFalse(string.IsNullOrWhiteSpace(sample.Source), $"{game.Id}: the sample says where it was taken from");
                Assert.AreNotEqual(sample.En, sample.Pl, $"{game.Id}: the Polish line is a translation");
                Assert.AreSame(sample, GameRegistry.SampleLine(game.Id), "any spelling of the game finds the same line");
            }
            Assert.IsNull(GameRegistry.SampleLine("NoSuchGame"));
        }

        // The sample must leave the manual frame button as high as in the empty pane.
        [TestMethod]
        public void SampleFitsThePane_AndAddsNoHeight()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in WindowRenderTests.Palettes)
                foreach (string lang in new[] { "pl-PL", "en-US" })
                foreach (GameManifest game in GameRegistry.Current.Listed.Where(g => GameRegistry.SampleLine(g.GameId) != null))
                {
                    double expanderWithSample = ExpanderTop(palette, lang, game.GameId, RegionPane.Sample, out var host, out var window);
                    var frame = (SampleLineFrame)window.FindName("RegionSample");
                    string name = $"setup-2-sample-{game.Id}-{lang.Substring(0, 2)}-{palette.ToLowerInvariant()}.png";
                    written.Add(Save(Snapshot(host), "window-" + name));
                    written.Add(SaveReview(Snapshot(host, 2.0), "setup/" + name));
                    Assert.AreEqual(Visibility.Visible, frame.Visibility, game.Id);
                    Assert.AreEqual(game.Desktop.Sample.Pl, frame.Card.SubtitleText.Text, game.Id);
                    Assert.AreEqual(game.Desktop.Sample.En, frame.English.Text, game.Id);
                    Assert.AreEqual(SampleLineFrame.EnglishSize, frame.English.FontSize, $"{game.Id}: the game's line never shrinks");
                    Assert.IsTrue(frame.BandSpeakerShown, $"{game.Id}: the game's band names the speaker, as its dialogue box does");
                    Assert.IsTrue(frame.Fits, $"{game.Id}: the Polish line and the English one fit under the chip (drawn at {frame.CardScale})");
                    Assert.IsTrue(frame.ActualHeight > 100 && frame.ActualWidth > 200, $"{game.Id}: the pane is {frame.ActualWidth}x{frame.ActualHeight}");

                    double expanderEmpty = ExpanderTop(palette, lang, game.GameId, RegionPane.Empty, out var before, out _);
                    written.Add(SaveReview(Snapshot(before, 2.0), "setup/" + name.Replace("-sample-", "-empty-")));
                    Assert.AreEqual(expanderEmpty, expanderWithSample, 0.5, $"{game.Id} {lang} {palette}: the sample moved \"Ustawię sam\"");
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        // Setup previews the saved style at the default size used to scale the pane.
        [TestMethod]
        public void SampleFitsThePane_InEveryLookThePlayerCanSave()
        {
            RunSta(() =>
            {
                var looks = new List<OverlayStyle>();
                foreach (OverlayPreset preset in Enum.GetValues<OverlayPreset>())
                foreach (string face in OverlayFonts.Bundled)
                foreach (int size in new[] { OverlayStyle.MinSize, OverlayStyle.PresetValues(preset).Size, OverlayStyle.MaxSize })
                    looks.Add(OverlayStyle.PresetValues(preset) with { FontFamily = face, Size = size });
                foreach (GameManifest game in GameRegistry.Current.Listed.Where(g => GameRegistry.SampleLine(g.GameId) != null))
                foreach (OverlayStyle look in looks)
                {
                    var frame = new SampleLineFrame { Width = 206, Height = 115, Look = look, Game = game.GameId };
                    frame.Measure(new Size(206, 115));
                    frame.Arrange(new Rect(0, 0, 206, 115));
                    frame.UpdateLayout();
                    Assert.IsTrue(frame.Fits, $"{game.Id} in {look.FontFamily} {look.Size}: drawn at {frame.CardScale}");
                    double letters = frame.Card.SubtitleText.FontSize * frame.CardScale;
                    double floor = SubtitleOverlayDefaults.FontSize * OverlayFonts.FaceScale(look.FontFamily) * SampleLineFrame.MinScale;
                    Assert.IsTrue(letters >= floor - 0.05, $"{game.Id} in {look.FontFamily} {look.Size}: letters {letters:0.00} px");
                }
            });
        }

        // With the game closed, keep the saved frame details but show a sample to avoid capturing the desktop.
        [TestMethod]
        public void KeptFrameWithTheGameClosed_ShowsTheSampleBesideTheSavedFrame()
        {
            var written = new List<string>();
            RunSta(() =>
            {
                foreach (string palette in WindowRenderTests.Palettes)
                {
                    var host = LoadLooseWindow("Views/OnboardingWindow.xaml", "pl-PL", out var window, palette);
                    OnboardingTests.Fill(host, window, OnboardingStep.Game, "pl-PL", "Genshin", gameRunning: false);
                    string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
                    ((TextBlock)window.FindName("RegionStatus")).Text = L("onb_Region_Manual", "");
                    ((TextBlock)window.FindName("RegionMonitor")).Text =
                        string.Format(new CultureInfo("pl-PL"), L("shell_Region_Monitor_Format", "{0}"), 1, 2560, 1440);
                    var hint = (TextBlock)window.FindName("RegionHint");
                    hint.Text = L("onb_Region_Hint", "");
                    hint.Visibility = Visibility.Visible;
                    ((UIElement)window.FindName("DetectRegionButton")).Visibility = Visibility.Visible;
                    var pane = OnboardingFlow.PreviewPane(frameSet: true, pickedGameRunning: false, drawnJustNow: false, captured: false, hasSample: true);
                    OnboardingWindow.ShowRegionPane(window.FindName, pane, "Genshin", OverlayStyle.Default, L);
                    Layout(host, 1000, 720);
                    Assert.AreEqual(Visibility.Visible, ((UIElement)window.FindName("RegionSample")).Visibility);
                    written.Add(SaveReview(Snapshot(host, 2.0), $"setup/setup-2-sample-kept-frame-pl-{palette.ToLowerInvariant()}.png"));
                }
            });
            foreach (string p in written) Console.WriteLine(p);
        }

        private static double ExpanderTop(string palette, string lang, string game, RegionPane pane, out Border host, out Window window)
        {
            host = LoadLooseWindow("Views/OnboardingWindow.xaml", lang, out window, palette);
            OnboardingTests.Fill(host, window, OnboardingStep.Game, lang, game, gameRunning: false);
            var h = host;
            string L(string key, string fallback) => h.TryFindResource(key) as string ?? fallback;
            OnboardingWindow.ShowRegionPane(window.FindName, pane, game, OverlayStyle.Default, L);
            Layout(host, 1000, 720);
            var expander = (FrameworkElement)window.FindName("ManualExpander");
            return expander.TranslatePoint(new Point(0, 0), host).Y;
        }
    }
}
