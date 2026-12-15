using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Experiments;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;
using AppConfig = GI_Subtitles.Core.Config.Config;

namespace GI_Test
{
    /// <summary>
    /// Help › Experiments: one row per experiment with its own switch, and a first switch-on that asks once. The pictures
    /// for the owner (dark theme, English and Polish): the section off, asking and on, and the Characters page without
    /// and with Read game screen. Output: %TEMP%\kaption-render\experiments-*.png.
    /// </summary>
    [TestClass]
    [DoNotParallelize] // the switches are Config keys, one Config per test process
    public class ExperimentsCardTests
    {
        private static Border Host(FrameworkElement child, string lang, bool characters = false)
        {
            var host = new Border { Child = child, Padding = new Thickness(24), UseLayoutRounding = true, SnapsToDevicePixels = true };
            host.Resources.MergedDictionaries.Add(Dictionary("Themes/Tokens.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary("Themes/Palette.Dark.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary("Resources/ModernStyles.xaml"));
            host.Resources.MergedDictionaries.Add(Dictionary("Themes/Shell.xaml"));
            if (characters)
            {
                host.Resources.MergedDictionaries.Add(Dictionary("Resources/CharacterPaletteDark.xaml"));
                host.Resources.MergedDictionaries.Add(Dictionary("Resources/CharacterLayoutPage.xaml"));
            }
            foreach (var d in Strings(lang)) host.Resources.MergedDictionaries.Add(d);
            host.SetResourceReference(Border.BackgroundProperty, "BgBrush");
            return host;
        }

        private static void Forget()
        {
            AppConfig.Remove(ExperimentSwitches.ScreenScanKey);
            AppConfig.Remove(ExperimentSwitches.AgreedKey);
        }

        private static CheckBox Switch(ExperimentsCard card) => Descendants<CheckBox>(card).Single();

        private static Button Answer(ExperimentsCard card, string key) =>
            Descendants<Button>(card).Single(b => Equals(b.Content, card.FindResource(key)));

        // As a click or the space bar does it: the current value, so the row's one-way binding stays.
        private static void Flip(CheckBox box, bool on)
        {
            box.SetCurrentValue(ToggleButton.IsCheckedProperty, on);
            DoEvents();
        }

        private static void Click(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            DoEvents();
        }

        [TestMethod]
        public void TheFirstSwitchOnAsksOnce_AndNotNowLeavesItOff()
        {
            Forget();
            RunSta(() =>
            {
                try
                {
                    var card = new ExperimentsCard();
                    Border host = Host(card, "en-US");
                    card.Refresh();
                    Layout(host, 760);
                    Assert.AreEqual(Visibility.Visible, card.Visibility);
                    ExperimentsCard.RowModel row = card.Shown.Single();
                    Assert.AreEqual(ExperimentSwitches.ScreenScan, row.Row.Id);
                    Assert.AreEqual("Read game screen", AutomationProperties.GetName(Switch(card)));
                    Assert.IsFalse(Switch(card).IsChecked == true, "off on a new profile");

                    // First switch-on: the question, and nothing is on yet.
                    Flip(Switch(card), true);
                    Assert.IsTrue(row.Asking);
                    Assert.IsFalse(Switch(card).IsChecked == true, "the switch shows what is true: still off");
                    Assert.IsFalse(ExperimentSwitches.ScreenScanOn);

                    // "Not now": still off, and a later switch-on asks again.
                    Click(Answer(card, "WhatsNew_NotNow"));
                    Assert.IsFalse(row.Asking);
                    Assert.IsFalse(ExperimentSwitches.ScreenScanOn);
                    Assert.IsFalse(ExperimentSwitches.HasAgreed(ExperimentSwitches.ScreenScan));
                    Flip(Switch(card), true);
                    Assert.IsTrue(row.Asking, "not agreed yet, so it asks again");

                    // "Turn on": on, and remembered.
                    Click(Answer(card, "WhatsNew_TurnOn"));
                    Assert.IsFalse(row.Asking);
                    Assert.IsTrue(ExperimentSwitches.ScreenScanOn);
                    Assert.IsTrue(Switch(card).IsChecked == true);
                    Assert.IsTrue(ExperimentSwitches.HasAgreed(ExperimentSwitches.ScreenScan));

                    // Off and on again: no question the second time.
                    Flip(Switch(card), false);
                    Assert.IsFalse(ExperimentSwitches.ScreenScanOn);
                    Flip(Switch(card), true);
                    Assert.IsFalse(row.Asking, "asked once");
                    Assert.IsTrue(ExperimentSwitches.ScreenScanOn);

                    // Drawn again (Help opened again, another language): the rows show the switches as they are.
                    card.Refresh();
                    Assert.IsTrue(card.Shown.Single().SwitchOn);
                }
                finally
                {
                    Forget();
                }
            });
        }

        [TestMethod]
        public void TheQuestionTakesTheKeyboard_AndTabReachesItsAnswers()
        {
            Forget();
            RunSta(() =>
            {
                var card = new ExperimentsCard();
                Border host = Host(card, "en-US");
                var window = new Window
                {
                    ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None,
                    Width = 800, Height = 500, Left = -16000, Top = -16000, Opacity = 0, Content = host,
                };
                try
                {
                    window.Show();
                    card.Refresh();
                    window.UpdateLayout();
                    CheckBox box = Switch(card);
                    // The switch comes first in its row, so Tab goes from it to "Turn on" and "Not now".
                    Assert.AreSame(box, ((Grid)box.Parent).Children[0]);
                    Flip(box, true);
                    window.UpdateLayout();
                    DoEvents();
                    Button turnOn = Answer(card, "WhatsNew_TurnOn");
                    Assert.IsTrue(turnOn.IsVisible);
                    Assert.AreSame(turnOn, FocusManager.GetFocusedElement(window), "Space or Enter now answers the question");
                    Click(Answer(card, "WhatsNew_NotNow"));
                    Assert.AreSame(box, FocusManager.GetFocusedElement(window), "back on the switch after an answer");
                }
                finally
                {
                    window.Close();
                    Forget();
                }
            });
        }

        [TestMethod]
        public void ListsTheSelectedGamesExperimentalReaders()
        {
            GameManifest helper = GameManifestLoader.Parse(System.IO.File.ReadAllText(
                System.IO.Path.Combine(RepoRoot(), "GI-Test", "Fixtures", "games", "helper-only.json")));
            RunSta(() =>
            {
                var card = new ExperimentsCard { GameSource = () => helper };
                Border host = Host(card, "pl-PL");
                card.Refresh();
                Layout(host, 760);
                CollectionAssert.AreEqual(new[] { ExperimentSwitches.ScreenScan, "reader.pulls" }, card.Shown.Select(r => r.Row.Id).ToArray());
                Assert.IsTrue(card.Shown.All(r => !r.SwitchOn));
                Assert.AreEqual("Odczyt ekranu gry", card.Shown[0].Title);
                Assert.AreEqual(2, Descendants<CheckBox>(card).Count(), "a switch per experiment");
            });
        }

        [TestMethod]
        public void RendersTheSectionAndTheCharactersPageForTheOwner()
        {
            Forget();
            RunSta(() =>
            {
                try
                {
                    foreach (string lang in new[] { "en-US", "pl-PL" })
                    {
                        string tag = lang[..2];
                        // The section: off, the question of a first switch-on, on.
                        var card = new ExperimentsCard();
                        Border host = Host(card, lang);
                        card.Refresh();
                        Layout(host, 760);
                        var shots = new List<BitmapSource> { Snapshot(host) };
                        Flip(Switch(card), true);
                        Layout(host, 760);
                        shots.Add(Snapshot(host));
                        Click(Answer(card, "WhatsNew_TurnOn"));
                        Layout(host, 760);
                        shots.Add(Snapshot(host));
                        Save(SideBySide(shots), $"experiments-section-{tag}.png");
                        Forget();

                        // Characters without the experiment, then with it: the button under the list is the only change.
                        var pages = new List<BitmapSource>();
                        foreach (bool on in new[] { false, true })
                        {
                            var page = new CharactersPage { GameSource = () => "Genshin", FetchImages = false, ScanAllowed = () => on };
                            Border frame = Host(page, lang, characters: true);
                            page.UsePalette(dark: true); // the host's dark palette arrived after the page joined it
                            Layout(frame, 900, 560);
                            Task load = page.LoadAsync("Genshin", _ => Task.FromResult(CharacterTeamIndexTests.Roster()));
                            var timer = System.Diagnostics.Stopwatch.StartNew();
                            while ((!load.IsCompleted || page.OverviewHost.Content == null) && timer.Elapsed < TimeSpan.FromSeconds(5))
                            {
                                DoEvents();
                                System.Threading.Thread.Sleep(5);
                            }
                            Assert.IsTrue(load.IsCompletedSuccessfully);
                            Layout(frame, 900, 560);
                            Assert.AreEqual(on ? Visibility.Visible : Visibility.Collapsed, page.ScanButton.Visibility);
                            pages.Add(Snapshot(frame));
                        }
                        Save(SideBySide(pages), $"experiments-characters-{tag}.png");
                    }
                }
                finally
                {
                    Forget();
                }
            });
        }
    }
}
