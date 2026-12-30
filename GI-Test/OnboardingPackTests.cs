using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Notices.WhatsNew;
using GI_Subtitles.Services.Observability;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Services.Usage;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using App = GI_Subtitles.App;

namespace GI_Test;

[TestClass, DoNotParallelize]
public class OnboardingPackTests
{
    internal static void ReachPrepare(OnboardingWindow setup, string game, string lang = "en-US")
    {
        foreach (var resources in RenderTestKit.Strings(lang))
            setup.Resources.MergedDictionaries.Add(resources);
        setup.Flow.Game = game;
        setup.Flow.EulaAccepted = setup.Flow.SignedIn = true;
        Assert.IsTrue(setup.Flow.Advance());
        Assert.IsTrue(setup.Flow.Advance());
        setup.NextButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.AreEqual(OnboardingStep.Prepare, setup.Flow.Step);
    }

    // SettingsWindow caches the data root on first use. Keep the suite's temporary root and restore its manifest.
    private readonly string _game = "Ferry" + Guid.NewGuid().ToString("N");
    private string _language;
    private string PackPath => GameDataPaths.TextMapGisub(_game, _language.ToUpperInvariant());
    private string _manifestPath;
    private byte[] _manifest;

    [TestInitialize]
    public void PreparePack()
    {
        Assert.AreEqual(TestEnvironment.DataDir, GameDataPaths.TestRoot);
        _language = Config.Get("Output", "PL") ?? "PL";
        _manifest = File.Exists(GameDataPaths.ManifestFile) ? File.ReadAllBytes(GameDataPaths.ManifestFile) : null;
        _manifestPath = GameDataPaths.ManifestFile;
        GameDataPaths.EnsureGameDir(_game);
        SaveManifest();
    }

    [TestCleanup]
    public void RestoreManifest()
    {
        if (_manifestPath == null) return;
        if (_manifest == null) File.Delete(_manifestPath);
        else File.WriteAllBytes(_manifestPath, _manifest);
        File.Delete(PackRecord.PathFor(PackPath));
        File.Delete(PackPath);
    }

    private void SaveManifest(bool refetch = false) => File.WriteAllText(_manifestPath, JsonSerializer.Serialize(
        new Dictionary<string, DictionarySyncService.ManifestEntry>
        {
            [_game.ToLowerInvariant() + "/" + _language.ToLowerInvariant()] = new()
            {
                Game = _game, Language = _language, FileVersionId = "ferry-v1", LocalPath = PackPath, Refetch = refetch
            }
        }));

    private void Install(bool record = true)
    {
        TestProtection.Create().EncryptBytes("""{"Stay here":"Zostań tutaj"}"""u8.ToArray(), PackPath);
        if (record) PackRecord.Write(PackPath, null, null, 1234);
    }

    [TestMethod]
    public void RerunningSetupDoesNotPromiseSubtitlesFromAStaleManifest()
    {
        RenderTestKit.RunSta(() =>
        {
            void Expect(MarkState pack, string reason, bool loaded = false, string lang = "en-US")
            {
                var setup = new OnboardingWindow(null, OnboardingMode.Rerun)
                {
                    ReadyState = (_, _) => new(loaded ? SetupIndex.Ready : SetupIndex.Unknown, SettingsWindow.EngineStatus.Ready, false)
                };
                try
                {
                    ReachPrepare(setup, _game, lang);
                    WaitForPack(setup.PackMark);
                    Assert.AreEqual(pack, setup.PackMark.State, reason);
                    Assert.AreEqual(loaded, setup.IndexText.Visibility == Visibility.Visible, reason);
                    Assert.AreEqual(setup.IndexText.Visibility, setup.IndexMark.Visibility, reason);
                    if (loaded) Assert.AreEqual(MarkState.Done, setup.IndexMark.State, reason);
                    setup.NextButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.AreEqual(OnboardingStep.Done, setup.Flow.Step);
                    WaitForPack(setup);
                    Assert.AreEqual(pack, setup.DonePackMark.State, reason);
                    bool ready = pack == MarkState.Done && loaded;
                    Assert.AreEqual(ready, setup.DoneStartText.Visibility == Visibility.Visible, reason);
                    Assert.AreEqual(setup.FindResource(ready ? "onb_Done_Heading" : "onb_Done_Saved"), setup.StepHeading.Text, reason);
                    if (pack == MarkState.Pending) CheckNarrowLayout(setup);
                }
                finally { setup.Close(); }
            }

            Assert.AreEqual("ferry-v1", DictionarySyncService.GetInstalledFileVersionId(_game, _language));
            Expect(MarkState.Warning, "the version survived a missing pack");
            Expect(MarkState.Warning, "a loaded index stays visible if the file disappears", loaded: true);
            File.WriteAllBytes(PackPath, new byte[1024]);
            Expect(MarkState.Warning, "a damaged file is not a subtitle pack");
            Install(record: false);
            Expect(MarkState.Pending, "an older file awaits the reader's check");
            using (var file = File.OpenWrite(PackPath)) file.SetLength(file.Length - 16);
            Expect(MarkState.Pending, "a block-aligned cut without a record cannot promise readiness", lang: "pl-PL");
            Install();
            Expect(MarkState.Done, "a complete installation with its subtitles loaded", loaded: true);
            SaveManifest(refetch: true);
            Expect(MarkState.Warning, "the loader has already rejected this file");
            SaveManifest();
            using (var file = File.OpenWrite(PackPath)) file.SetLength(file.Length - 16);
            Expect(MarkState.Warning, "the header survived a cut pack");
        });
    }

    // Minus and screen readers toggle a box without a click.
    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(false, false, true)]
    public void APrivacyOptOut_IsKept_HoweverItWasMade_AndNeverPretendsToBeSaved(bool crash, bool usage, bool firstRun = false)
    {
        RenderTestKit.RunSta(() =>
        {
            string[] keys = [CrashConsent.EnabledKey, CrashConsent.TextVersionKey, CrashConsent.PromptShownKey, CrashConsent.PromptShownAtKey,
                CrashConsent.QuestionVersionKey, CrashConsent.PcFactsKey, UsageConsent.EnabledKey, UsageConsent.AskedKey];
            var before = keys.Where(Config.Has).ToDictionary(key => key, key => Config.Get<object>(key));
            OnboardingWindow setup = null;
            try
            {
                CrashConsent.Default.Answer(true, "test");
                UsageConsent.Default.Answer(true, "test");
                setup = new OnboardingWindow(null, firstRun ? OnboardingMode.FirstRun : OnboardingMode.Rerun);
                setup.EulaCheck.IsChecked = true;
                if (setup.CrashCheck.IsChecked != crash) Toggle(setup.CrashCheck);
                if (setup.UsageCheck.IsChecked != usage) Toggle(setup.UsageCheck);
                static void Toggle(System.Windows.Controls.CheckBox box) =>
                    ((IToggleProvider)new CheckBoxAutomationPeer(box).GetPattern(PatternInterface.Toggle)).Toggle();
                static (bool, bool) Saved()
                {
                    using var saved = JsonDocument.Parse(File.ReadAllText(Config.SettingsFilePath));
                    return (saved.RootElement.GetProperty(CrashConsent.EnabledKey).GetBoolean(),
                        saved.RootElement.GetProperty(UsageConsent.EnabledKey).GetBoolean());
                }
                void Next() => setup.NextButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                using (File.Open(Config.SettingsFilePath, FileMode.Open, FileAccess.Read, FileShare.None)) Next();
                Assert.AreEqual((OnboardingStep.Welcome, Visibility.Visible), (setup.Flow.Step, setup.PrivacyError.Visibility));
                Assert.AreEqual((true, true), Saved());
                Next();
                Assert.AreNotEqual(OnboardingStep.Welcome, setup.Flow.Step);
                Assert.AreEqual((crash, usage), Saved());
            }
            finally
            {
                // A first setup asks before it closes.
                typeof(OnboardingWindow).GetField("_finishing", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(setup, true);
                setup.Close();
                foreach (string key in keys)
                    if (before.TryGetValue(key, out var value)) Config.Set(key, value);
                    else Config.Remove(key);
            }
        });
    }

    [TestMethod]
    [DataRow("pl-PL")]
    [DataRow("en-US")]
    public void AnInstalledPackNeedsTheSelectedGamesLiveSubtitles(string lang)
    {
        RenderTestKit.RunSta(() =>
        {
            Install();
            var state = new SetupReadiness(SetupIndex.Unknown, SettingsWindow.EngineStatus.Ready, false);
            var setup = new OnboardingWindow(null, OnboardingMode.Rerun) { ReadyState = (_, _) => state };
            try
            {
                ReachPrepare(setup, _game, lang);
                WaitForPack(setup.PackMark);
                Assert.AreEqual(MarkState.Done, setup.PackMark.State);
                Assert.AreEqual(MarkState.Pending, setup.IndexMark.State);
                Assert.AreEqual(setup.FindResource("onb_Index_Unknown"), setup.IndexText.Text);
                state = state with { Index = SetupIndex.Loading };
                setup.RefreshRerun();
                Assert.AreEqual(MarkState.Working, setup.IndexMark.State);
                state = state with { Index = SetupIndex.Failed };
                setup.RefreshRerun();
                Assert.AreEqual(MarkState.Warning, setup.IndexMark.State);
                Assert.AreEqual(setup.FindResource("onb_Index_Failed"), setup.IndexText.Text);
                setup.NextButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                void Check(SetupIndex index, string guidance, SettingsWindow.EngineStatus reader = SettingsWindow.EngineStatus.Ready)
                {
                    state = new(index, reader, false);
                    setup.RefreshRerun();
                    WaitForPack(setup);
                    Assert.AreEqual(MarkState.Done, setup.DonePackMark.State);
                    Assert.AreEqual(setup.FindResource(guidance == null ? "onb_Done_Heading" : "onb_Done_Saved"), setup.StepHeading.Text);
                    Assert.AreEqual(guidance == null, setup.DoneStartText.Visibility == Visibility.Visible);
                    Assert.AreEqual(guidance != null, setup.DoneIndexText.Visibility == Visibility.Visible);
                    if (guidance != null) Assert.AreEqual(setup.FindResource(guidance), setup.DoneIndexText.Text);
                }

                Check(SetupIndex.Failed, "onb_Index_Failed");
                Check(SetupIndex.Loading, "onb_Index_Loading");
                Check(SetupIndex.Ready, null);
                Check(SetupIndex.Ready, "onb_Reader_Failed", SettingsWindow.EngineStatus.Failed);
                Check(SetupIndex.Restart, "onb_Index_Restart");
                File.Delete(PackPath);
                state = state with { Index = SetupIndex.Loading, Source = SetupSource.Preparing };
                setup.RefreshRerun();
                Assert.AreEqual(MarkState.Working, setup.DonePackMark.State);
                Assert.AreEqual(Visibility.Collapsed, setup.DoneStartText.Visibility);
                state = state with { Index = SetupIndex.Ready, Source = SetupSource.Pack };
                setup.RefreshRerun();
                WaitForPack(setup);
                Assert.AreEqual(MarkState.Warning, setup.DonePackMark.State);
                Assert.AreEqual(Visibility.Collapsed, setup.DoneStartText.Visibility);

                // A deferred game switch can outlast the download and installation.
                state = state with { Index = SetupIndex.Restart };
                setup.RefreshRerun();
                Assert.AreEqual(MarkState.Pending, setup.DonePackMark.State);
                Assert.AreEqual(Visibility.Visible, setup.DoneIndexText.Visibility);
                Assert.AreEqual(Visibility.Collapsed, setup.DoneStartText.Visibility);
                state = state with { Source = SetupSource.Downloading };
                setup.RefreshRerun();
                Assert.AreEqual(MarkState.Working, setup.DonePackMark.State);
                state = state with { Source = SetupSource.Preparing };
                setup.RefreshRerun();
                Assert.AreEqual(MarkState.Working, setup.DonePackMark.State);
                Install();
                Check(SetupIndex.Restart, "onb_Index_Restart");
            }
            finally { setup.Close(); }
        });
    }

    private static void WaitForPack(OnboardingWindow setup) => WaitForPack(setup.DonePackMark);

    private static void WaitForPack(StatusMark mark)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (mark.State == MarkState.Working)
        {
            Assert.IsTrue(DateTime.UtcNow < deadline, "the pack check did not finish");
            RenderTestKit.DoEvents();
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AFirstRunDownloadFinishingOutOfSightLeavesTheAutomaticStartExplanationForHome(bool closeEarly)
    {
        RenderTestKit.RunSta(() =>
        {
            using var license = TestProtection.UseFakeLicense();
            var sync = new TaskCompletionSource();
            string[] keys = ["Game", "Input", "Output", "SetupCompleted", "SetupDismissed", SettingsWindow.Intro25SeenKey,
                SettingsWindow.FirstLinePendingKey, SettingsWindow.AutoStartTranslationKey,
                GI_Subtitles.Services.Detection.DialogueAreaCounters.FirstRunPendingKey,
                SpotlightRules.SeenWuWaKey, SpotlightRules.SeenEndfieldKey, IntroMemory.Key,
                ConfigWhatsNewMemory.SeenThroughKey, ConfigWhatsNewMemory.EnabledKey];
            var before = keys.Where(Config.Has).ToDictionary(key => key, key => Config.Get<object>(key));
            var outcome = App.FirstRunOutcome;
            try
            {
                Config.Set("Input", "EN");
                Config.Remove(ConfigWhatsNewMemory.SeenThroughKey);
                Config.Remove(ConfigWhatsNewMemory.EnabledKey);
                Config.Set(SettingsWindow.AutoStartTranslationKey, true);
                Config.Set(SettingsWindow.Intro25SeenKey, false);
                var setup = new OnboardingWindow(App.LicenseService, OnboardingMode.FirstRun)
                {
                    InitialSync = () => sync.Task
                };
                try
                {
                    ReachPrepare(setup, _game);
                    setup.NextButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.AreEqual(OnboardingStep.Done, setup.Flow.Step);
                    Assert.AreEqual(MarkState.Working, setup.DonePackMark.State);
                    Assert.AreEqual(Visibility.Collapsed, setup.DoneStartText.Visibility);
                    if (!closeEarly)
                    {
                        Install();
                        sync.SetResult();
                        RenderTestKit.DoEvents();
                        Assert.AreEqual(MarkState.Done, setup.DonePackMark.State);
                        Assert.AreEqual(Visibility.Visible, setup.DoneStartText.Visibility);
                        Assert.AreEqual(setup.FindResource("onb_Done_Index"), setup.DoneIndexText.Text);
                        Assert.AreEqual(setup.FindResource("onb_Done_Saved"), setup.StepHeading.Text);
                    }
                }
                finally { setup.FinishButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); }
                App.FirstRunOutcome = setup.Result;
                Assert.IsFalse(Config.Get(SettingsWindow.Intro25SeenKey, false));
                var home = new SettingsWindow("2.5.0", null);
                try
                {
                    Assert.AreEqual(Visibility.Visible, home.Intro25Card.Visibility);
                    if (closeEarly) CheckDownloadOnRerun(home, sync);
                }
                finally { home.RealClose(); }
            }
            finally
            {
                sync.TrySetResult();
                App.FirstRunOutcome = outcome;
                foreach (string key in keys)
                    if (before.TryGetValue(key, out var value)) Config.Set(key, value);
                    else Config.Remove(key);
            }
        });
    }

    private void CheckDownloadOnRerun(SettingsWindow home, TaskCompletionSource sync)
    {
        var previous = DictionarySyncService.CurrentDownload;
        var rerun = new OnboardingWindow(null, OnboardingMode.Rerun);
        try
        {
            home.LoadedGame = () => _game;
            home.ConnectSetup(rerun);
            File.WriteAllText(_manifestPath, "{}");
            Config.Set("Game", _game);
            Config.Set("Output", "other");
            home.TrackSetupSync(App.InitialStartupStatus.DownloadingTranslations, sync.Task);
            Config.Set("Output", _language);
            DictionarySyncService.PublishProgress(new("other", _language, 0.1, 100));
            ReachPrepare(rerun, _game);
            WaitForPack(rerun.PackMark);
            Assert.AreEqual(MarkState.Warning, rerun.PackMark.State);
            DictionarySyncService.PublishProgress(new(_game, "other", 0.2, 100));
            RenderTestKit.DoEvents();
            Assert.AreEqual(MarkState.Warning, rerun.PackMark.State);

            // The first pass left no pack. A later sign-in starts a new sync for the current selection.
            DictionarySyncService.PublishProgress(null);
            home.TrackSetupSync(App.InitialStartupStatus.Ready, sync.Task);
            sync.SetResult();
            RenderTestKit.DoEvents();
            var repeat = new TaskCompletionSource();
            home.TrackSetupSync(App.InitialStartupStatus.DownloadingTranslations, repeat.Task);
            home.UpdateDashboardStatus();
            Assert.AreEqual(MarkState.Working, rerun.PackMark.State);
            Assert.AreEqual(SetupSource.Pack, rerun.ReadyState("other", _language).Source);
            Assert.AreEqual(SetupSource.Pack, rerun.ReadyState(_game, "other").Source);
            DictionarySyncService.PublishProgress(new(_game.ToLowerInvariant(), _language.ToLowerInvariant(), 0.3, 100));
            RenderTestKit.DoEvents();
            Assert.AreEqual(MarkState.Working, rerun.PackMark.State);
            rerun.NextButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.AreEqual(rerun.FindResource("onb_Done_PackDownloading"), rerun.DonePackText.Text);
            // Production clears progress, installs the file, records it, then finishes the sync.
            DictionarySyncService.PublishProgress(null);
            RenderTestKit.DoEvents();
            Assert.AreEqual(MarkState.Working, rerun.DonePackMark.State);
            Assert.AreEqual(rerun.FindResource("shell_Protect_Working_Title"), rerun.DonePackText.Text);
            Install();
            SaveManifest();
            home.TrackSetupSync(App.InitialStartupStatus.Ready, repeat.Task);
            home.UpdateDashboardStatus();
            repeat.SetResult();
            WaitForPack(rerun);
            Assert.AreEqual(MarkState.Done, rerun.DonePackMark.State);
            Assert.AreEqual(Visibility.Collapsed, rerun.DoneStartText.Visibility, "the index is still absent");
            Assert.IsFalse(Config.Get(SettingsWindow.Intro25SeenKey, false));
        }
        finally
        {
            DictionarySyncService.PublishProgress(previous);
            rerun.Close();
        }
    }

    private static void CheckNarrowLayout(OnboardingWindow setup)
    {
        // Effective space after 125% display scaling and 200% text on a 1366 x 768 laptop.
        var root = (FrameworkElement)setup.Content;
        foreach (int width in new[] { 540, 360 })
        {
            RenderTestKit.Layout(root, width, 280);
            Assert.IsTrue(setup.StepScroller.ViewportHeight > 0);
            foreach (var item in new FrameworkElement[] { setup.DonePackText, setup.SecondaryButton, setup.FinishButton })
            {
                var box = item.TransformToAncestor(root).TransformBounds(new Rect(item.RenderSize));
                Assert.IsTrue(box.Width > 0 && box.Left >= 0 && box.Right <= root.ActualWidth, item.Name);
                if (item != setup.DonePackText)
                    Assert.IsTrue(box.Height > 0 && box.Top >= 0 && box.Bottom <= root.ActualHeight, item.Name);
            }
        }
    }
}
