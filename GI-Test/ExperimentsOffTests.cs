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
    // Experiments require opt-in. Until then they must not capture, fetch, register shortcuts, start timers or notify.
    [TestClass]
    [DoNotParallelize] // the switches are Config keys, one Config per test process
    public class ExperimentsOffTests
    {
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
                // Manual roster selection remains available when screen reading is off.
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
                // Stale controls must respect consent before window lookup, network access or timer creation.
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
                // Disabling a pending scan must preserve manual picks and discard late results.
                var catalog = CharacterTeamIndexTests.Roster();
                var items = Items(catalog);
                bool on = true;
                var scan = new GuideScanView { ReadingAllowed = () => on };
                foreach (var d in Strings("en-US")) scan.Resources.MergedDictionaries.Add(d);
                scan.Start(null, catalog, items, () => { });
                scan.ShowCharacters(items, manual: true);
                on = false;
                scan.ApplyReading();
                var guides = GuideScanTests.Guides(GuideScanTests.Feed);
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
                Assert.IsFalse(ExperimentSwitches.ScreenScanOn, "a new profile has the scan off");
                Assert.AreEqual(GameWindowState.NotFound, GuideScreen.FindGame("Genshin").State);
                Assert.IsNull(GuideScreen.Read(IntPtr.Zero, "Genshin", null, Array.Empty<System.Drawing.Rectangle>(), roster, null, CancellationToken.None));
                Assert.AreEqual(0, QuestGuides.LoadAsync(GameRegistry.QuestGuidesGame("genshin"), CancellationToken.None).GetAwaiter().GetResult().Length);
                Assert.AreEqual(0, lookups, "no game window looked for, so nothing captured");
                Assert.AreEqual(0, downloads, "the guide list is not fetched");

                AppConfig.Set(ExperimentSwitches.ScreenScanKey, true);
                GuideScreen.FindGame("Genshin");
                Assert.IsNull(GuideScreen.Read(IntPtr.Zero, "Genshin", null, Array.Empty<System.Drawing.Rectangle>(), roster, null, CancellationToken.None));
                Assert.AreEqual(2, QuestGuides.LoadAsync(GameRegistry.QuestGuidesGame("genshin"), CancellationToken.None).GetAwaiter().GetResult().Length);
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
            // Checking Windows quiet hours does not send a notice.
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
            // Keep confirmed characters after an update even when the experimental scanner defaults to off.
            string[] confirmed = CharacterTeamIndexTests.Roster().Characters.Take(2).Select(c => c.Id).ToArray();
            Assert.IsTrue(OwnedRoster.TryRead("genshin", out var before));
            string[] added = confirmed.Except(before).ToArray();
            Assert.IsTrue(OwnedRoster.AddRange("genshin", confirmed));
            try
            {
                Assert.IsFalse(ExperimentSwitches.ScreenScanOn);
                Assert.IsTrue(OwnedRoster.TryRead("genshin", out var saved));
                CollectionAssert.IsSubsetOf(confirmed, saved.ToArray());
                foreach (GameManifest game in GameRegistry.Current.Listed)
                {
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
