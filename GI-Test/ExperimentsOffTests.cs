using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using GI_Subtitles.Core.Input;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Experiments;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Notices.WhatsNew;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;
using AppConfig = GI_Subtitles.Core.Config.Config;

namespace GI_Test
{
    /// <summary>
    /// The owner's rule for experiments (5 December 2026): off by default, in an Experiments section, inert when off.
    /// Every test here runs on the test profile as a new install has it, with no experiment switched on: nothing of an
    /// experiment shows, captures, fetches, registers a key, starts a timer or sends a notice.
    /// </summary>
    [TestClass]
    [DoNotParallelize] // the switches are Config keys, one Config per test process
    public class ExperimentsOffTests
    {
        /// <summary>Visible as a player would see it: the element and every parent up the tree.</summary>
        private static bool Shown(DependencyObject element)
        {
            for (var d = element; d != null; d = VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d))
                if (d is UIElement { Visibility: not Visibility.Visible }) return false;
            return true;
        }

        private static CharacterListItem[] Items(CharacterCatalog catalog) => catalog.Characters
            .Select(c => new CharacterListItem { Id = c.Id, Display = c.Name, Name = c.Name, Initial = c.Name[..1] }).ToArray();

        private static void Pump(Task task)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!task.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(5))
            {
                DoEvents();
                System.Threading.Thread.Sleep(5);
            }
            Assert.IsTrue(task.IsCompletedSuccessfully, "the page loaded");
        }

        [TestMethod]
        public void ExperimentsOff_CharactersPageShowsNoScanButton()
        {
            RunSta(() =>
            {
                var page = new CharactersPage { GameSource = () => "Genshin", FetchImages = false };
                foreach (var d in Strings("en-US")) page.Resources.MergedDictionaries.Add(d);
                Pump(page.LoadAsync("Genshin", _ => Task.FromResult(CharacterTeamIndexTests.Roster())));
                Assert.AreEqual(CharactersPage.PageState.Ready, page.State);
                Assert.IsFalse(Shown(page.ScanButton), "no Read game screen button while the experiment is off");
                Assert.IsTrue(Shown(page.CharacterList), "the rest of the page is there");
            });
        }

        [TestMethod]
        public void ExperimentsOff_RosterPickerOffersNoScreenRead()
        {
            RunSta(() =>
            {
                // The endgame panel's "Pick your characters" opens the same view as a plain picker: the saved roster is
                // not an experiment, reading the screen is.
                var catalog = CharacterTeamIndexTests.Roster();
                var items = Items(catalog);
                var scan = new GuideScanView();
                foreach (var d in Strings("en-US")) scan.Resources.MergedDictionaries.Add(d);
                scan.Start(null, catalog, items, () => { });
                scan.ShowCharacters(items, manual: true);
                Assert.AreEqual(items.Length, scan.Choices.Items.Count, "every character can be picked by hand");
                foreach (var read in new FrameworkElement[] { scan.Names, scan.Quests, scan.Watch, scan.Cancel })
                    Assert.IsFalse(Shown(read), $"{read.Name}: no way to read the screen while the experiment is off");
                Assert.IsFalse(Shown(scan.Help), "no words about reading the screen");
            });
        }

        [TestMethod]
        public void ExperimentsOff_TheScanViewReadsNothing()
        {
            RunSta(() =>
            {
                // A read started anyhow (a stale button, a screen reader) stops at the switch: before the game is
                // looked for, before the guide list is fetched, before the watch makes its timer and its stop window.
                var catalog = CharacterTeamIndexTests.Roster();
                var items = Items(catalog);
                var scan = new GuideScanView();
                foreach (var d in Strings("en-US")) scan.Resources.MergedDictionaries.Add(d);
                scan.Start(null, catalog, items, () => { });
                foreach (var read in new ButtonBase[] { scan.Names, scan.Quests, scan.Watch })
                {
                    read.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    DoEvents();
                    Assert.AreEqual("", scan.Status.Text ?? "", $"{read.Name}: nothing started");
                    Assert.AreEqual(Visibility.Collapsed, scan.Cancel.Visibility, $"{read.Name}: no read in progress");
                }

                // The control: with the switch on the same click goes in (and stops at the reader, which no test has).
                scan.ReadingAllowed = () => true;
                scan.Names.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                DoEvents();
                Assert.AreEqual((string)scan.FindResource("Scan_Loading"), scan.Status.Text);
            });
        }

        [TestMethod]
        public void ExperimentsOff_ALateReadPublishesNothing()
        {
            RunSta(() =>
            {
                // Switched off while a watch waits for its next read: what it found so far never comes back over the
                // hand picker (the quest links, the planner), and the characters picked by hand stay.
                var catalog = CharacterTeamIndexTests.Roster();
                var items = Items(catalog);
                bool on = true;
                var scan = new GuideScanView { ReadingAllowed = () => on };
                foreach (var d in Strings("en-US")) scan.Resources.MergedDictionaries.Add(d);
                scan.Start(null, catalog, items, () => { });
                scan.ShowCharacters(items, manual: true);
                on = false;
                scan.ApplyReading();
                var guides = QuestGuides.Parse(GuideScanTests.Feed);
                scan.ShowWatchResults(guides, interrupted: false);
                scan.ShowQuests(guides);
                Assert.AreEqual(items.Length, scan.Choices.Items.Count, "the hand-picked list stays");
                Assert.AreEqual(0, scan.Guides.Items.Count, "no quest links");
                Assert.AreEqual(Visibility.Collapsed, scan.Planner.Visibility, "no planner link");
            });
        }

        [TestMethod]
        public void ExperimentsOff_NoGameLookupNoCaptureNoGuideList()
        {
            int lookups = 0, downloads = 0;
            var find = GuideScreen.FindClient;
            var download = QuestGuides.Download;
            GuideScreen.FindClient = _ => { lookups++; return (GameWindowState.NotFound, null); };
            QuestGuides.Download = (_, _) => { downloads++; return Task.FromResult(GuideScanTests.Feed); };
            var roster = CharacterTeamIndexTests.Roster();
            try
            {
                // Whoever calls (a view, a stale task, a later feature): off, the scan's own code stops first.
                Assert.IsFalse(ExperimentSwitches.ScreenScanOn, "a new profile has the scan off");
                Assert.AreEqual(GameWindowState.NotFound, GuideScreen.FindGame("Genshin").State);
                Assert.IsNull(GuideScreen.Read(IntPtr.Zero, "Genshin", null, Array.Empty<System.Drawing.Rectangle>(), roster, null, CancellationToken.None));
                Assert.AreEqual(0, QuestGuides.LoadAsync(CancellationToken.None).GetAwaiter().GetResult().Length);
                Assert.AreEqual(0, lookups, "no game window looked for, so nothing captured");
                Assert.AreEqual(0, downloads, "the guide list is not fetched");

                // The control: switched on, the same calls reach the window lookup and the download.
                AppConfig.Set(ExperimentSwitches.ScreenScanKey, true);
                GuideScreen.FindGame("Genshin");
                Assert.IsNull(GuideScreen.Read(IntPtr.Zero, "Genshin", null, Array.Empty<System.Drawing.Rectangle>(), roster, null, CancellationToken.None));
                Assert.AreEqual(2, QuestGuides.LoadAsync(CancellationToken.None).GetAwaiter().GetResult().Length);
                Assert.AreEqual(2, lookups);
                Assert.AreEqual(1, downloads);
            }
            finally
            {
                GuideScreen.FindClient = find;
                QuestGuides.Download = download;
                AppConfig.Remove(ExperimentSwitches.ScreenScanKey);
            }
        }

        [TestMethod]
        public void ExperimentsOff_EverySwitchStartsOff()
        {
            // Every listed game lists the scan first; a manifest's experimental reader joins it, off as well.
            foreach (GameManifest game in GameRegistry.Current.Listed)
            {
                var rows = ExperimentSwitches.Rows(game, (_, fallback) => fallback);
                Assert.AreEqual(ExperimentSwitches.ScreenScan, rows[0].Id, game.Id);
                Assert.IsTrue(rows.All(r => !ExperimentSwitches.IsOn(r.Id)), game.Id);
            }
            GameManifest helper = GameManifestLoader.Parse(System.IO.File.ReadAllText(
                System.IO.Path.Combine(RepoRoot(), "GI-Test", "Fixtures", "games", "helper-only.json")));
            var withReader = ExperimentSwitches.Rows(helper, (_, fallback) => fallback);
            CollectionAssert.AreEqual(new[] { ExperimentSwitches.ScreenScan, "reader.pulls" }, withReader.Select(r => r.Id).ToArray());
            Assert.IsFalse(ExperimentSwitches.IsOn("reader.pulls"));
            Assert.IsTrue(withReader.All(r => !string.IsNullOrWhiteSpace(r.Title) && !string.IsNullOrWhiteSpace(r.Ask)));
        }

        [TestMethod]
        public void ExperimentsOff_NoNewHotkeyAndNoNotice()
        {
            // Only regular actions may claim shortcuts. An experiment brings none of its own.
            int[] approved = [9000, 9001, 9002, 9003, 9004, 9005, 9006,
                HotkeySettingsManager.FixLineHotkeyId, HotkeySettingsManager.PlayerChatHotkeyId];
            CollectionAssert.AreEquivalent(approved,
                HotkeySettingsManager.GetDefaultSettings().Hotkeys.Select(h => h.Id).ToArray());
            // Nor does the scan register a key or send a tray notice anywhere in its code. (The watch's stop window may
            // read Windows' quiet hours through GuessNoticeGate: a question, never a notice.)
            var sends = new System.Text.RegularExpressions.Regex(
                @"\b(?:RegisterHotKey|HotkeySettingsManager|HotkeySettings|NoticeGate|ShowBalloonTip|INotifyIcon|NotifyIcon)\b");
            string[] files =
            {
                "Services/Experiments/ExperimentSwitches.cs", "Services/Characters/GuideScan.cs", "Services/Characters/GuideScreen.cs",
                "Services/Characters/QuestWatch.cs", "Views/GuideScanView.xaml.cs", "Views/QuestWatchWindow.xaml.cs",
                "Views/ExperimentsCard.xaml.cs", "Views/SettingsWindow.Experiments.cs",
            };
            foreach (string file in files)
            {
                string code = System.IO.File.ReadAllText(System.IO.Path.Combine(RepoRoot(), "GI-Subtitles", file));
                var hit = sends.Match(code);
                Assert.IsFalse(hit.Success, $"{file}: {hit.Value}");
            }
        }

        [TestMethod]
        public void ExperimentsOff_APlayerWhoUsedTheScanKeepsTheirRosterAndIsToldWhereItIs()
        {
            // No release had the scan (it came after 2.6.4), only test builds. Whoever used it there finds the switch off
            // after the update, the characters they confirmed still saved, and a line on Start that says where it is.
            string[] confirmed = CharacterTeamIndexTests.Roster().Characters.Take(2).Select(c => c.Id).ToArray();
            Assert.IsTrue(OwnedRoster.TryRead("genshin", out var before));
            string[] added = confirmed.Except(before).ToArray(); // the cleanup takes back only these
            Assert.IsTrue(OwnedRoster.AddRange("genshin", confirmed));
            try
            {
                Assert.IsFalse(ExperimentSwitches.ScreenScanOn);
                Assert.IsTrue(OwnedRoster.TryRead("genshin", out var saved));
                CollectionAssert.IsSubsetOf(confirmed, saved.ToArray());
                foreach (GameManifest game in GameRegistry.Current.Listed)
                {
                    // The 2.6.5 card, the first release after the test builds.
                    WhatsNewPlan plan = WhatsNewPlanner.Lead(new WhatsNewCatalog(WhatsNewCatalog.Default.Entries.Where(e => e.Since <= new Version(2, 6, 5))),
                        new WhatsNewInputs { SeenThrough = new Version(2, 6, 4), Game = game.Id });
                    Assert.AreEqual(WhatsNewPlanState.Show, plan.State, game.Id);
                    Assert.IsTrue(plan.Rows.Any(r => r.Id == "screen-scan-experiment-2.6.5"), game.Id);
                }
            }
            finally
            {
                OwnedRoster.RemoveRange("genshin", added);
            }
        }
    }
}
