// "Start with Windows" has five doors (2026-12-05: on by default, and easy to switch off): setup's last step, the
// switch in Settings, the "New in Kaption" card's button, the list's switch, and the tray icon's menu. All of them go
// through StartWithWindowsSwitch, so what one stores is what every other reads. GI-Test never touches the real
// profile or this PC's start-up list: the switch here has a memory store and a fake Run-key writer, or the test
// run's temporary Config with a fake writer.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Settings;
using GI_Subtitles.Core.UI;
using GI_Subtitles.Services.Notices.WhatsNew;
using GI_Subtitles.Services.Startup;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;
using AppConfig = GI_Subtitles.Core.Config.Config;

namespace GI_Test
{
    [TestClass]
    [DoNotParallelize]
    public class StartWithWindowsSwitchTests
    {
        private const string Key = WindowsStartup.SettingKey;
        private const string AnswersKey = ConfigWhatsNewMemory.AnswersKey;
        private const string VersionKey = "ConfigMigrationVersion";

        private bool _hadKey, _value, _hadAnswers, _hadVersion;
        private string[] _answers;
        private int _version;

        [TestInitialize]
        public void SetUp()
        {
            _hadKey = AppConfig.Has(Key);
            _value = AppConfig.Get(Key, false);
            _hadAnswers = AppConfig.Has(AnswersKey);
            _answers = AppConfig.Get<string[]>(AnswersKey, null);
            _hadVersion = AppConfig.Has(VersionKey);
            _version = AppConfig.Get<int>(VersionKey, 0);
        }

        [TestCleanup]
        public void TearDown()
        {
            if (_hadKey) AppConfig.Set(Key, _value); else AppConfig.Remove(Key);
            if (_hadAnswers) AppConfig.Set(AnswersKey, _answers); else AppConfig.Remove(AnswersKey);
            if (_hadVersion) AppConfig.Set(VersionKey, _version); else AppConfig.Remove(VersionKey);
        }

        private static (StartWithWindowsSwitch Switch, MemorySettingsStore Store, List<bool> RunKey) Fake(bool? stored = null)
        {
            var store = new MemorySettingsStore();
            if (stored is bool b) store.With(Key, b);
            var runKey = new List<bool>();
            return (new StartWithWindowsSwitch(store, runKey.Add), store, runKey);
        }

        [TestMethod]
        public void SwitchingOff_IsStoredExactlyLikeTheSettingsCheckbox_AndTheRunKeyFollowsAtOnce()
        {
            var (sw, store, runKey) = Fake(stored: true);

            sw.Set(false, "the tray");

            // The Settings checkbox always wrote one bool under "AutoStart" and applied it at once: the same here.
            CollectionAssert.AreEqual(new (string, object)[] { (Key, false) }, store.Writes);
            CollectionAssert.AreEqual(new[] { false }, runKey);
            Assert.IsFalse(sw.IsOn);

            sw.Set(true, "Settings");
            CollectionAssert.AreEqual(new (string, object)[] { (Key, false), (Key, true) }, store.Writes);
            CollectionAssert.AreEqual(new[] { false, true }, runKey);
            Assert.IsTrue(sw.IsOn);
        }

        [TestMethod]
        public void AnOffThatAlreadyHolds_IsStillAChoiceTheProfileKeeps()
        {
            // Never chosen reads as off in code; clicking off must still leave the key behind, or the next
            // migration would see a profile that never chose.
            var (sw, store, _) = Fake();
            Assert.IsFalse(sw.IsOn);

            sw.Set(false, "the news card");

            Assert.IsTrue(store.Values.ContainsKey(Key));
            Assert.AreEqual(false, store.Values[Key]);
        }

        [TestMethod]
        public void EveryDoorTellsTheOthers()
        {
            var (sw, _, _) = Fake(stored: true);
            var heard = new List<bool>();
            sw.Changed += heard.Add;

            sw.Set(false, "the news card");
            sw.Set(true, "setup");

            CollectionAssert.AreEqual(new[] { false, true }, heard);
        }

        [TestMethod]
        public void ARunKeyThatCannotBeWritten_DoesNotLoseTheChoice()
        {
            var store = new MemorySettingsStore().With(Key, true);
            var sw = new StartWithWindowsSwitch(store, _ => throw new InvalidOperationException("the key is locked by policy"));
            var heard = new List<bool>();
            sw.Changed += heard.Add;

            sw.Set(false, "the tray");

            Assert.IsFalse(sw.IsOn, "the setting is saved, and the next launch repairs the entry");
            CollectionAssert.AreEqual(new[] { false }, heard);
        }

        [TestMethod]
        public void OffFromTheCardOrTheTray_StaysOff_AfterTheMigrationAndLaterStarts()
        {
            var runKey = new List<bool>();
            // Real Config (the test run's temporary profile), the fake Run-key writer.
            var sw = new StartWithWindowsSwitch(ConfigSettingsStore.Instance, runKey.Add);
            foreach (bool fromTheTray in new[] { false, true })
            {
                AppConfig.Remove(Key);
                AppConfig.Remove(AnswersKey);
                AppConfig.Set(VersionKey, 5);

                // The update installs and the migration switches it on, once.
                ConfigMigrations.RunAll();
                Assert.IsTrue(AppConfig.Get(Key, false), "never chosen: on after the update");

                // One click, from the card or from the tray.
                sw.Set(false, fromTheTray ? "the tray" : "the news card");
                Assert.IsFalse(AppConfig.Get(Key, true));

                // Later starts, and the same migration run from the old level again: still off.
                ConfigMigrations.RunAll();
                AppConfig.Set(VersionKey, 5);
                ConfigMigrations.RunAll();
                Assert.IsTrue(AppConfig.Has(Key));
                Assert.IsFalse(AppConfig.Get(Key, true), fromTheTray ? "tray" : "card");
                Assert.IsFalse(sw.IsOn);
            }
        }

        // ── The tray's item ──────────────────────────────────────────────

        [TestMethod]
        public void TheTrayItem_ShowsTheSetting_AndAClickStoresLikeSettings()
        {
            var (sw, store, runKey) = Fake(stored: true);
            using var tray = new StartWithWindowsTrayItem(sw, () => "Start with Windows");

            Assert.AreEqual("Start with Windows", tray.Item.Text);
            Assert.IsTrue(tray.Item.Checked, "ticked while it is on");

            tray.Item.PerformClick();
            Assert.IsFalse(tray.Item.Checked);
            CollectionAssert.AreEqual(new (string, object)[] { (Key, false) }, store.Writes, "the same bool under the same key");
            CollectionAssert.AreEqual(new[] { false }, runKey);

            tray.Item.PerformClick();
            Assert.IsTrue(tray.Item.Checked);
            CollectionAssert.AreEqual(new (string, object)[] { (Key, false), (Key, true) }, store.Writes);
        }

        [TestMethod]
        public void TheTrayItem_FollowsTheOtherDoors_AndTheMenuOpening()
        {
            var (sw, store, _) = Fake(stored: false);
            using var tray = new StartWithWindowsTrayItem(sw, () => "Uruchamiaj z systemem Windows");
            Assert.IsFalse(tray.Item.Checked);

            sw.Set(true, "Settings");
            Assert.IsTrue(tray.Item.Checked, "switched on in Settings: the tick follows");
            sw.Set(false, "the news card");
            Assert.IsFalse(tray.Item.Checked, "switched off on the card: the tick follows");

            // A value changed without the switch (Config.json edited by hand, a sync): the menu reads it as it opens.
            store.Values[Key] = true;
            tray.Refresh();
            Assert.IsTrue(tray.Item.Checked);
        }

        [TestMethod]
        public void ATrayItemThatIsGone_NoLongerListens()
        {
            var (sw, _, _) = Fake(stored: true);
            var tray = new StartWithWindowsTrayItem(sw, () => "Start with Windows");
            tray.Dispose();

            sw.Set(false, "Settings");

            Assert.IsTrue(tray.Item.Checked, "a disposed item is left as it was");
        }

        // ── The card's button, the Settings switch and the list, in the real window ──

        private static WhatsNewRow ShippedRow(bool polish, bool on = true)
        {
            WhatsNewEntry entry = WhatsNewCatalog.Default.Entries.Single(e => e.Id == "start-with-windows-on-2.6.5");
            return WhatsNewRows.Build(new[] { entry }, polish, new Dictionary<string, string>(), _ => on).Single();
        }

        [TestMethod]
        public void TheShippedCard_HasAnOffButton_InBothLanguages_WithTheLineThatSaysItIsOff()
        {
            foreach (bool polish in new[] { false, true })
            {
                WhatsNewRow row = ShippedRow(polish);
                Assert.AreEqual(WhatsNewActions.StartWithWindowsOff, row.Entry.Action);
                Assert.IsFalse(string.IsNullOrWhiteSpace(row.ActionLabel), "the button has a label");
                Assert.IsFalse(string.IsNullOrWhiteSpace(row.Done), "the card says it is off afterwards");
                // The body names both ways out, in the player's words: the button and the tray icon.
                StringAssert.Contains(row.Body, polish ? "zegar" : "clock");
                StringAssert.Contains(row.Done, polish ? "zegar" : "clock");
            }
        }

        [TestMethod]
        public void TheCardsButton_SwitchesItOff_LikeSettings_AndTheFourPlacesAgree()
        {
            RunSta(() =>
            {
                using var license = TestProtection.UseFakeLicense();
                AppConfig.Set(Key, true);
                var w = new SettingsWindow("2.5.0", null, 1.0);
                try
                {
                    string L(string key, string fallback) => w.TryFindResource(key) as string ?? fallback;
                    var card = w.WhatsNewLeadCard;
                    WhatsNewRow row = ShippedRow(polish: false);
                    card.Apply(new[] { row }, list: false, L);
                    Layout(card, 960);

                    var check = w.AutoStartCheckBox;
                    check.IsChecked = true;
                    Assert.IsTrue(AppConfig.Get(Key, false));

                    // One click on the card's own button.
                    Button off = Descendants<Button>(card).Single(b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "WhatsNewSwitchOff");
                    Assert.AreEqual(row.ActionLabel, off.Content);
                    off.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

                    Assert.IsTrue(AppConfig.Has(Key));
                    Assert.IsFalse(AppConfig.Get(Key, true), "stored as the Settings switch stores it");
                    Assert.AreEqual(false, check.IsChecked, "the Settings switch follows");
                    Assert.AreEqual(Visibility.Visible, card.Shown[0].DoneVisibility, "the card says it is off");
                    Assert.AreEqual(Visibility.Collapsed, card.Shown[0].OffVisibility, "the button is spent");
                    Assert.AreEqual(Visibility.Collapsed, card.Shown[0].BodyVisibility, "the card no longer claims it starts with Windows");

                    // The card drawn again (another language, back from the list) while it is off: it still says so,
                    // as ShowWhatsNewRows builds the rows (what is true now), not as they were at the start.
                    card.Apply(new[] { ShippedRow(polish: true, on: false) }, list: false, L);
                    Layout(card, 960);
                    Assert.AreEqual(Visibility.Visible, card.Shown[0].DoneVisibility, "redrawn: still says it is off");
                    Assert.AreEqual(Visibility.Collapsed, card.Shown[0].OffVisibility, "redrawn: no button for what is already off");
                    Assert.AreEqual(Visibility.Collapsed, card.Shown[0].BodyVisibility);
                    card.Apply(new[] { row }, list: false, L);
                    card.SyncDoneRows(_ => false);

                    // The Settings switch back on: the card gives the button back, the tray's switch reads on.
                    check.IsChecked = true;
                    Assert.IsTrue(AppConfig.Get(Key, false));
                    Assert.AreEqual(Visibility.Visible, card.Shown[0].OffVisibility);
                    Assert.AreEqual(Visibility.Collapsed, card.Shown[0].DoneVisibility);
                    Assert.IsTrue(StartWithWindowsSwitch.Default.IsOn);

                    // And off from Settings: the card follows without a click on it.
                    check.IsChecked = false;
                    Assert.IsFalse(AppConfig.Get(Key, true));
                    Assert.AreEqual(Visibility.Visible, card.Shown[0].DoneVisibility);
                }
                finally
                {
                    w.RealClose();
                }
            });
        }

        [TestMethod]
        public void TheListsSwitch_GoesThroughTheSameDoor()
        {
            RunSta(() =>
            {
                using var license = TestProtection.UseFakeLicense();
                AppConfig.Set(Key, true);
                var w = new SettingsWindow("2.5.0", null, 1.0);
                try
                {
                    string L(string key, string fallback) => w.TryFindResource(key) as string ?? fallback;
                    var card = w.WhatsNewLeadCard;
                    card.Apply(new[] { ShippedRow(polish: false) }, list: true, L);
                    Layout(card, 960);

                    var toggle = Descendants<CheckBox>(card).Single(c => c.Visibility == Visibility.Visible);
                    toggle.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, false);

                    Assert.IsFalse(AppConfig.Get(Key, true));
                    Assert.AreEqual(false, w.AutoStartCheckBox.IsChecked);
                    Assert.AreEqual(Visibility.Collapsed, card.Shown[0].OffVisibility, "the list has its switch; the button is for the card");
                }
                finally
                {
                    w.RealClose();
                }
            });
        }

        /// <summary>
        /// The tray icon cannot be built in a test, so its wiring is pinned in the source: the menu gets the item made
        /// from the one switch, with the label that Settings uses, and refreshes it as the menu opens.
        /// </summary>
        [TestMethod]
        public void TheProductionTrayMenu_HoldsTheItemOfTheOneSwitch()
        {
            string root = RepoRoot() ?? throw new AssertInconclusiveException("Repository root not found.");
            string source = File.ReadAllText(Path.Combine(root, "GI-Subtitles", "Core", "UI", "INotifyIcon.cs"));
            StringAssert.Contains(source, "new StartWithWindowsTrayItem(Services.Startup.StartWithWindowsSwitch.Default");
            StringAssert.Contains(source, "GetLocalizedString(\"Config_AutoStart\"");
            StringAssert.Contains(source, "contextMenuStrip.Items.Add(startWithWindowsItem.Item)");
            // Read again each time the menu opens (the setting may have changed with no event, e.g. an edited Config.json).
            Assert.IsTrue(Regex.IsMatch(source, @"ContextMenuStrip_Opening\([^)]*\)\s*\{[^}]*startWithWindowsItem\?\.Refresh\(\)"), "refreshed as the menu opens");
            foreach (string lang in new[] { "en-US", "pl-PL" })
                StringAssert.Contains(File.ReadAllText(Path.Combine(root, "GI-Subtitles", "Resources", $"Strings.{lang}.xaml")), "x:Key=\"Config_AutoStart\"");
        }

        // ── One door, by construction ──────────────────────────────────────

        /// <summary>
        /// The doors cannot drift apart if none of them writes the setting itself: the key is stored and applied only
        /// in StartWithWindowsSwitch. A new place that sets "AutoStart" on its own fails here.
        /// </summary>
        [TestMethod]
        public void OnlyTheSwitchWritesTheSetting()
        {
            string root = RepoRoot() ?? throw new AssertInconclusiveException("Repository root not found.");
            string app = Path.Combine(root, "GI-Subtitles");
            var write = new Regex(@"(Config\s*\.\s*Set\s*\(\s*(?:[\w.]*WindowsStartup\s*\.\s*)?SettingKey\b|Config\s*\.\s*Set\s*\(\s*""AutoStart""|WindowsStartup\s*\.\s*ApplySetting\s*\()");
            var offenders = new List<string>();
            int seen = 0;
            foreach (string file in Directory.EnumerateFiles(app, "*.cs", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(app, file).Replace('\\', '/');
                if (rel.StartsWith("obj/") || rel.StartsWith("bin/")) continue;
                seen++;
                // The switch itself, the file that defines ApplySetting, and the launch repair in the tray (it applies, never chooses).
                if (rel is "Services/Startup/StartWithWindowsSwitch.cs" or "Services/Startup/WindowsStartup.cs") continue;
                foreach (Match m in write.Matches(File.ReadAllText(file)))
                {
                    // The launch repair in the tray applies what is stored; it is the one allowed caller of ApplySetting.
                    if (rel == "Core/UI/INotifyIcon.cs" && m.Value.Contains("ApplySetting")) continue;
                    offenders.Add(rel + ": " + m.Value);
                }
            }
            Assert.IsTrue(seen > 100, "the walk found the app's sources");
            Assert.AreEqual(0, offenders.Count, "these write the setting themselves instead of using StartWithWindowsSwitch: " + string.Join("; ", offenders));
        }
    }
}
