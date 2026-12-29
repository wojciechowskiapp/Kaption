using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using GI_Subtitles.Models;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.OCR;
using GI_Subtitles.Services.Security;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;
using AppConfig = GI_Subtitles.Core.Config.Config;

namespace GI_Test
{
    /// <summary>The Settings window's own reload, as the app runs it: the real window, a real pack on disk, the real swap.</summary>
    [TestClass]
    public class SettingsWindowReloadTests
    {
        private const string Line = "The wind is picking up and the ships are leaving early";

        // The two games share the test profile. Keep another case's selections out of the running matcher.
        private sealed class SubtitleSelection : IDisposable
        {
            private readonly Dictionary<string, object> _before;

            public SubtitleSelection(string game)
            {
                Assert.AreEqual(TestEnvironment.DataDir, GameDataPaths.TestRoot);
                var values = new Dictionary<string, object>
                {
                    ["Game"] = game, ["Input"] = "EN", ["Output"] = "PL", ["Output2"] = null, ["PlayerName"] = null,
                    ["LocalSubtitles.StarRail.EN"] = null, ["LocalSubtitles.Genshin.EN"] = null,
                    ["LocalSubtitles.Genshin.EN.ES"] = null, ["LocalSubtitles.Genshin.ES.EN"] = null,
                    ["LocalSubtitles.Genshin.FR.EN"] = null,
                };
                _before = values.Keys.ToDictionary(key => key, key => AppConfig.Get<object>(key));
                AppConfig.SetMany(values);
            }

            public void Dispose() => AppConfig.SetMany(_before);
        }

        private static void Pump(Task task)
        {
            var until = DateTime.UtcNow.AddSeconds(60);
            while (!task.IsCompleted)
            {
                Assert.IsTrue(DateTime.UtcNow < until, "the reload did not finish");
                DoEvents();
                Thread.Sleep(5);
            }
            task.GetAwaiter().GetResult();
        }

        /// <summary>
        /// A player with nothing to translate with (a damaged file, or a start without internet) gets subtitles from the
        /// Start card or the returning connection, in the same run, and never loses a file to a download that brought
        /// nothing. Star Rail: its missing dialogue graph is not downloaded.
        /// </summary>
        [TestMethod, DoNotParallelize]
        public void NoUsableSubtitles_AreRepairedWithoutARestart_AndOnlyTheDamagedFileIsReplaced()
        {
            RunSta(() =>
            {
                using var license = TestProtection.UseFakeLicense();
                using var selection = new SubtitleSelection("StarRail");
                string dir = Directory.CreateDirectory(GameDataPaths.GameDir("StarRail")).FullName;
                string source = GameDataPaths.TextMapJson("StarRail", "EN"), pack = GameDataPaths.TextMapJson("StarRail", "PL");
                var helper = new FileProtectionHelper(FileProtectionFactory.Create());
                // Keyed by text id, so a load needs the game's own text too.
                void WriteSource() => File.WriteAllText(source, "{" + string.Join(",", Enumerable.Range(1, 40).Select(i => $"\"{i}\":\"{(i == 1 ? Line : "line " + i)}\"")) + "}");
                void WritePack() => helper.SaveDictionary(Enumerable.Range(1, 40).ToDictionary(i => $"{i}", _ => "nowy"), pack, "PL");
                string zeroed = new('\0', 5000);   // what a power cut leaves
                void Clear() { foreach (string f in Directory.GetFiles(dir, "TextMap*")) File.Delete(f); }

                (bool Source, bool Pack) there = default;
                int fetches = 0;
                bool serverAnswers = true;
                Task waitForInstall = Task.CompletedTask;
                async Task Fetch()   // the app's own skips a file that is there
                {
                    fetches++;
                    there = (File.Exists(source), helper.FileExists(pack));
                    await waitForInstall;
                    if (serverAnswers && !there.Source) WriteSource();
                    if (serverAnswers && !there.Pack) WritePack();
                }
                void Run(Action<SettingsWindow> steps)
                {
                    var w = new SettingsWindow("2.5.0", null, 1.0) { FetchGameData = Fetch, NetworkSettle = TimeSpan.Zero, AvailableMemory = () => 32L << 30 };
                    try { steps(w); } finally { w.RealClose(); }
                }
                void PumpToSubtitles(SettingsWindow w, Func<Task> retry)
                {
                    var shown = new List<StartCardKind?>();
                    var title = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(System.Windows.Controls.TextBlock.TextProperty, typeof(System.Windows.Controls.TextBlock));
                    EventHandler note = (_, _) => shown.Add(w.CardKind);
                    title.AddValueChanged(w.StateCardTitle, note);
                    try
                    {
                        Task work = retry();
                        shown.Insert(0, w.CardKind);   // a card that does not change raises nothing
                        Pump(work);
                    }
                    finally { title.RemoveValueChanged(w.StateCardTitle, note); }
                    string cards = string.Join(", ", shown);
                    Assert.IsTrue(shown.Contains(StartCardKind.BuildingIndex), $"the player does not see that the subtitles are being prepared: {cards}");
                    Assert.IsFalse(shown.Contains(StartCardKind.PackMissing) || shown.Contains(StartCardKind.PackUnreadable), $"the card asks for the download again while it works: {cards}");
                    Assert.IsTrue(w.IsMatcherReady);
                    Assert.AreEqual("nowy", w.contentDict[Line]);
                }
                var router = AppRestartPrompt.Router;
                AppRestartPrompt.Router = new RestartRouter(() => true, _ => false, () => Assert.Fail("Later must not restart"));
                try
                {
                    Clear();
                    Run(w =>
                    {
                        var setup = new OnboardingWindow(null, OnboardingMode.Rerun);
                        try
                        {
                            w.LoadedGame = () => "StarRail";
                            w.GameSwitchAwaitsRestart = () => GameSwitchHold.AwaitsRestart("StarRail", AppConfig.Get("Game", ""));
                            w.ConnectSetup(setup);
                            var read = setup.ReadyState;
                            var shown = new List<(SetupSource Source, SetupIndex Index)>();
                            setup.ReadyState = (game, language) =>
                            {
                                var state = read(game, language);
                                shown.Add((state.Source, state.Index));
                                return state;
                            };

                            async Task Download(bool firstLoad)
                            {
                                var install = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                                waitForInstall = install.Task;
                                var previous = DictionarySyncService.CurrentDownload;
                                var work = firstLoad ? w.Load() : w.RetryPackWhenBackOnlineAsync();
                                try
                                {
                                    if (firstLoad) OnboardingPackTests.ReachPrepare(setup, "StarRail");
                                    Assert.AreEqual(MarkState.Working, setup.PackMark.State, "waiting for the file");
                                    DictionarySyncService.PublishProgress(new("starrail", "pl", 0.8, 100));
                                    DoEvents();
                                    Assert.AreEqual(SetupSource.Downloading, shown[^1].Source);
                                    DictionarySyncService.PublishProgress(null);
                                    DoEvents(); // production clears progress before installing the file
                                    Assert.AreEqual(MarkState.Working, setup.PackMark.State);
                                    Assert.AreEqual((SetupSource.Preparing, SetupIndex.Loading), shown[^1]);
                                    Assert.AreEqual(SetupSource.Pack, read("Genshin", "PL").Source);
                                    Assert.AreEqual(SetupSource.Pack, read("StarRail", "DE").Source);
                                    Assert.IsFalse(helper.FileExists(pack));
                                }
                                finally
                                {
                                    DictionarySyncService.PublishProgress(previous);
                                    install.SetResult();
                                    await work;
                                }
                            }
                            // The startup probe left no file. Its automatic retry fails too, then the connection returns.
                            serverAnswers = false;
                            Pump(Download(firstLoad: true));
                            DoEvents();
                            Assert.AreEqual((true, 0), (w.Matcher.Loaded, w.Matcher.EntryCount));
                            Assert.AreEqual(StartCardKind.PackMissing, w.CardKind);
                            Assert.IsFalse(shown.Contains((SetupSource.Pack, SetupIndex.Loading)), "setup checked the file during indexing");
                            Assert.AreEqual((SetupSource.Pack, SetupIndex.Failed), shown[^1]);
                            Assert.AreEqual(Visibility.Collapsed, setup.IndexText.Visibility);
                            serverAnswers = true;
                            PumpToSubtitles(w, () => Download(firstLoad: false));
                            DoEvents();
                            Assert.AreEqual(Visibility.Visible, setup.IndexText.Visibility);
                            Assert.AreEqual(MarkState.Done, setup.IndexMark.State, "the open step follows the real reload");

                            string ready = w.DashDictStatus.Text;
                            var loadedTip = w.DictChip.ToolTip;
                            Assert.IsNotNull(loadedTip);
                            void ExpectRestart()
                            {
                                w.UpdateDashboardStatus();
                                Assert.AreEqual(setup.FindResource("onb_Index_Restart"), setup.IndexText.Text);
                                Assert.AreNotEqual(MarkState.Done, setup.IndexMark.State);
                                Assert.AreNotEqual(ready, w.DashDictStatus.Text);
                                Assert.AreNotEqual(loadedTip, w.DictChip.ToolTip);
                                Assert.IsFalse(string.IsNullOrEmpty(AutomationProperties.GetHelpText(w.DashDictStatus)));
                                Assert.AreEqual(w.DictChip.ToolTip, AutomationProperties.GetHelpText(w.DashDictStatus));
                            }

                            AppConfig.Set("Input", "JP");
                            try { ExpectRestart(); }
                            finally { AppConfig.Set("Input", "EN"); }
                            AppConfig.Set("Output", "DE");
                            try
                            {
                                w.UpdateDashboardStatus();
                                Assert.AreNotEqual(MarkState.Done, setup.IndexMark.State);
                                Assert.AreNotEqual(ready, w.DashDictStatus.Text);
                            }
                            finally { AppConfig.Set("Output", "PL"); }
                            void Pick(string game)
                            {
                                setup.Flow.Game = game;
                                Pump(w.SelectPackAsync(new TranslationPackInfo { Game = game, Language = "PL", LocalPath = GameDataPaths.TextMapJson(game, "PL") },
                                    _ => throw new InvalidOperationException("Already installed")));
                            }
                            Pick("Genshin");
                            ExpectRestart();
                            Pick("StarRail");
                            w.UpdateDashboardStatus();
                            Assert.AreEqual(MarkState.Done, setup.IndexMark.State, "Later twice leaves the original index usable");
                            Assert.AreEqual(ready, w.DashDictStatus.Text);
                            Assert.AreEqual(loadedTip, w.DictChip.ToolTip);
                            AppRestartPrompt.Router.Request(new RestartRequest { Tag = SettingsWindow.TranslationRestartTag });
                            AppRestartPrompt.Router.Request(new RestartRequest { Tag = "logs" });
                            ExpectRestart(); // a later unrelated request cannot hide an unapplied reload
                        }
                        finally { setup.Close(); }
                        Pump(w.RetryPackWhenBackOnlineAsync());
                        Assert.AreEqual(2, fetches, "a connection that comes back while subtitles are loaded downloads nothing");
                    });
                    AppRestartPrompt.Router.Settle(null); // the remaining cases open a fresh session

                    foreach (string damage in new[] { zeroed, "{\"1\":\"The wi" })
                    {
                        Clear();
                        File.WriteAllText(source, damage);
                        WritePack();
                        Run(w =>
                        {
                            Pump(w.CheckDataAsync());
                            Assert.IsTrue(w.PackDamaged, "the card has to say the file is damaged, not that it is loading");
                            PumpToSubtitles(w, w.RetryPackAsync);
                            Assert.AreEqual((false, true), there, "the game's text is the damaged file, the pack is healthy");
                        });
                    }

                    Clear();
                    WriteSource();
                    File.WriteAllText(pack, zeroed);
                    Run(w =>
                    {
                        Pump(w.CheckDataAsync());
                        serverAnswers = false;
                        Pump(w.RetryPackAsync());
                        Assert.IsTrue(helper.FileExists(pack), "nothing came, so the file has to stay");
                        Assert.IsTrue(w.PackDamaged);
                        serverAnswers = true;
                        PumpToSubtitles(w, w.RetryPackAsync);
                        Assert.AreEqual((true, false), there);
                        Assert.IsFalse(w.PackUnreadable);
                        Assert.AreEqual(0, Directory.GetFiles(dir, "*.old").Length, "the damaged file is left behind");
                    });
                }
                finally
                {
                    AppRestartPrompt.Router = router;
                    try { Clear(); } catch { /* best-effort */ }
                }
            });
        }

        /// <summary>
        /// A pack broken by a power cut comes back by itself at the start, once: a published file that is broken again costs
        /// no third 100 MB. A pack this PC cannot open stays on the disk until its replacement is there, so a start
        /// without internet loses nothing. The real sync against a loopback server.
        /// </summary>
        [TestMethod]
        public void AnUnreadablePack_IsReplacedByItself_Once_AndStaysWhenNothingComes()
        {
            RunSta(() =>
            {
                using var license = TestProtection.UseFakeLicense();
                var activation = GI_Subtitles.App.LicenseService.CurrentActivation;
                activation.DeviceSessionJwt = "fake-jwt-for-tests";
                activation.DistributionKey = new byte[32];

                byte[] published = System.Text.Encoding.UTF8.GetBytes($$"""{"{{Line}}":"nowy"}""");
                string listing = $$"""{"items":[{"id":"fv1","game":"starrail","language":"pl","version":"4.0","file_size":{{published.Length}},"file_sha256":"{{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(published))}}"}]}""";
                bool online = true;
                int downloads = 0;
                Action onDownload = null;
                using var server = new StubApi(path =>
                {
                    if (!online) return (503, "{}"u8.ToArray());
                    if (path.Contains("/files?")) return (200, System.Text.Encoding.UTF8.GetBytes(listing));
                    if (!path.Contains("/download/") || path.Contains("gamedata")) return (404, "{}"u8.ToArray());
                    downloads++;
                    onDownload?.Invoke();
                    return (200, published);
                });
                AppConfig.Set("ApiUrl", server.BaseUrl);
                AppConfig.Set("Game", "StarRail");
                AppConfig.Set("Input", "EN");
                AppConfig.Set("Output", "PL");
                AppConfig.Remove("Output2");
                string dir = Directory.CreateDirectory(GameDataPaths.GameDir("StarRail")).FullName;
                string pack = Path.Combine(dir, "TextMapPL.gisub");
                void Clear()
                {
                    foreach (string f in Directory.GetFiles(dir, "TextMap*")) File.Delete(f);
                    File.Delete(GameDataPaths.ManifestFile);
                }
                void Start(Action<SettingsWindow> check)
                {
                    var w = new SettingsWindow("2.5.0", null, 1.0) { AvailableMemory = () => 32L << 30 };
                    try { Pump(w.CheckDataAsync()); check(w); } finally { w.RealClose(); }
                }
                void Subtitles(SettingsWindow w)
                {
                    Assert.IsTrue(w.IsMatcherReady, "no subtitles");
                    Assert.AreEqual("nowy", w.contentDict[Line]);
                }
                try
                {
                    Clear();
                    File.WriteAllText(GameDataPaths.TextMapJson("StarRail", "EN"), $$"""{"1":"{{Line}}"}""");
                    var install = new DictionarySyncService(new GI_Subtitles.Services.Network.KaptionApiClient(), GI_Subtitles.App.LicenseService, FileProtectionFactory.Create());
                    Pump(Task.Run(() => install.SyncAsync("StarRail", "PL", CancellationToken.None)));
                    Assert.AreEqual(1, downloads);

                    File.WriteAllBytes(pack, new byte[5000]);
                    Start(Subtitles);
                    Assert.AreEqual(2, downloads, "the damaged pack was not downloaded again");
                    File.WriteAllBytes(pack, new byte[5000]);
                    Start(w => Assert.IsTrue(w.PackDamaged));
                    Assert.AreEqual(2, downloads, "the same published file is repeated once");

                    TestProtection.Create(seed: 7).EncryptBytes(published, pack);   // sealed on another PC
                    byte[] before = File.ReadAllBytes(pack);
                    online = false;
                    Start(w => Assert.IsTrue(w.PackUnreadable));
                    CollectionAssert.AreEqual(before, File.ReadAllBytes(pack), "nothing came, so the file has to stay");
                    online = true;
                    Start(Subtitles);
                    Assert.AreEqual(3, downloads);

                    // A live reload reads the old file while its replacement downloads, and fails: the repair still ends with subtitles.
                    TestProtection.Create(seed: 7).EncryptBytes(published, pack);
                    var w = new SettingsWindow("2.5.0", null, 1.0) { AvailableMemory = () => 32L << 30 };
                    using var reloaded = new ManualResetEventSlim();
                    var started = new TaskCompletionSource();
                    onDownload = () => { started.TrySetResult(); reloaded.Wait(TimeSpan.FromSeconds(20)); };
                    try
                    {
                        Task load = w.CheckDataAsync();
                        Pump(started.Task);
                        Pump(w.ReloadTranslationAsync(TranslationReloadScope.Pack, "a sync refreshed the text"));
                        Assert.IsTrue(w.PackUnreadable, "the reload was to fail on the old file");
                        reloaded.Set();
                        Pump(load);
                        Subtitles(w);
                    }
                    finally { reloaded.Set(); onDownload = null; w.RealClose(); }
                }
                finally
                {
                    AppConfig.Remove("ApiUrl");
                    AppConfig.Set("Game", "Genshin");
                    PackAvailability.Reset();
                    try { Clear(); } catch { /* best-effort */ }
                }
            });
        }

        [TestMethod, DoNotParallelize]
        public void APackUpdate_IsLoadedByTheWindowWhileItKeepsTheOldOne_AndTheRestartCardGoes()
        {
            RunSta(() =>
            {
                using var license = TestProtection.UseFakeLicense();
                using var selection = new SubtitleSelection("Genshin");
                string dir = GameDataPaths.GameDir("Genshin");
                Directory.CreateDirectory(dir);
                string en = GameDataPaths.TextMapJson("Genshin", "EN");
                var helper = new FileProtectionHelper(FileProtectionFactory.Create());
                void Install(string translation)
                {
                    helper.SaveDictionary(new Dictionary<string, string> { [Line] = translation }, GameDataPaths.TextMapJson("Genshin", "PL"), "PL");
                    // What the sync does with the caches of the pack it replaced.
                    GameDataUpdateService.InvalidateDownstreamCaches(dir, "PL", preserveTargetGisub: true);
                }
                File.WriteAllText(en, $$"""{"1":"{{Line}}"}""");
                string local = Directory.CreateDirectory(Path.Combine(dir, "PlayerMaps")).FullName;
                // Whatever is in front of the test run must not get a dialog: a router that always finds the game in front.
                var realRouter = AppRestartPrompt.Router;
                AppRestartPrompt.Router = new GI_Subtitles.Views.Shell.RestartRouter(() => false, _ => false, () => { });
                try
                {
                    Install("stary");
                    // Its own figure: a PC short of memory refuses the reload, and the test then fails on a null matcher.
                    var w = new SettingsWindow("2.5.0", null, 1.0) { AvailableMemory = () => 32L << 30 };
                    try
                    {
                        // A context that is already there keeps the reload to the pack (no graph to fetch in a test).
                        w.ContextEngine = new NormalizedDialogueContext();

                        Pump(w.ReloadTranslationAsync(TranslationReloadScope.Pack, "first load"));
                        var running = w.Matcher;
                        var runningDictionary = w.contentDict;
                        Assert.AreEqual("stary", new SubtitleResolver().Resolve(Line, "", w.ContextEngine, running, runningDictionary).Content);

                        Task SelectRemote(string language, TaskCompletionSource<bool> download) =>
                            w.SelectPackAsync(new TranslationPackInfo
                            {
                                Game = "StarRail", Language = language, Source = TranslationPackSource.RemoteAvailable
                            }, _ => download.Task);

                        // Selecting an installed pack supersedes a download even if the pack was already active.
                        var delayed = new TaskCompletionSource<bool>();
                        Task older = SelectRemote("ES", delayed);
                        Pump(w.SelectPackAsync(new TranslationPackInfo
                        {
                            Game = "Genshin", Language = "PL", LocalPath = GameDataPaths.TextMapJson("Genshin", "PL")
                        }, _ => throw new InvalidOperationException("The selected pack is installed.")));
                        delayed.SetResult(true);
                        Pump(older);
                        Assert.AreEqual("Genshin", AppConfig.Get("Game", ""));
                        Assert.AreEqual("PL", AppConfig.Get("Output", ""));

                        // A restart was asked for while the game was in front: the card has it, and the reload settles it.
                        AppRestartPrompt.Router.Request(new GI_Subtitles.Views.Shell.RestartRequest { Title = "t", Body = "b", Tag = SettingsWindow.TranslationRestartTag });

                        Install("nowy");
                        Task reload = w.ReloadTranslationAsync(TranslationReloadScope.Pack, "pack downloaded");
                        Assert.AreSame(running, w.Matcher, "the running matcher stays in use until the new one is ready");
                        Assert.AreSame(runningDictionary, w.contentDict);
                        Assert.AreEqual("stary", runningDictionary[Line]);
                        Pump(reload);

                        Assert.AreNotSame(running, w.Matcher);
                        Assert.AreEqual("nowy", new SubtitleResolver().Resolve(Line, "", w.ContextEngine, w.Matcher, w.contentDict).Content);
                        Assert.AreEqual("stary", runningDictionary[Line], "the dictionary that was in use is not rewritten");
                        Assert.IsNull(AppRestartPrompt.Router.Pending, "the change is applied: nothing is left to restart for");

                        // Local subtitles must reach the running window without changing the configured pack.
                        string ready = w.DashDictStatus.Text;
                        string spanishFile = Path.Combine(local, "TextMapES.json");
                        File.WriteAllText(spanishFile, """{"1":"Los barcos salen pronto."}""");
                        w.LocalTarget.SelectedValue = "ES";
                        Pump(w.ChangeLocalSubtitlesAsync(local));
                        Assert.AreEqual("ES", w.ActiveLocalPair?.Target);
                        Assert.AreEqual("PL", AppConfig.Get("Output", ""));
                        AppRestartPrompt.Router.Request(new RestartRequest { Title = "Logging", Tag = "logs" });
                        w.UpdateDashboardStatus();
                        Assert.AreEqual(ready, w.DashDictStatus.Text);
                        Assert.IsNotNull(w.DictChip.ToolTip, "the player's own loaded subtitles need no Kaption pack");
                        AppRestartPrompt.Router.Settle("logs");
                        Assert.AreEqual("Los barcos salen pronto.", new SubtitleResolver().Resolve(Line, "", w.ContextEngine, w.Matcher, w.contentDict).Content);
                        File.Delete(GameDataPaths.TextMapGisub("Genshin", "PL"));
                        var setup = new OnboardingWindow(null, OnboardingMode.Rerun);
                        var readerState = w.Engine;
                        const string autoKey = SettingsWindow.AutoStartTranslationKey;
                        var savedAuto = AppConfig.Get<object>(autoKey);
                        try
                        {
                            // A failed rebuild keeps the old reader available for another read.
                            w.IsEngineReady = () => true;
                            w.SetEngineStatus(SettingsWindow.EngineStatus.Failed);
                            w.ConnectSetup(setup);
                            OnboardingPackTests.ReachPrepare(setup, "Genshin", "pl-PL");
                            Assert.AreEqual(MarkState.Warning, setup.ReaderMark.State);
                            Assert.AreEqual(setup.FindResource("LocalMap_Title"), setup.PackText.Text);
                            Assert.AreEqual(MarkState.Done, setup.IndexMark.State);
                            setup.NextButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                            Assert.AreEqual(setup.FindResource("LocalMap_Title"), setup.DonePackText.Text);
                            foreach (bool auto in new[] { true, false })
                            {
                                AppConfig.Set(autoKey, auto);
                                w.UpdateDashboardStatus();
                                Assert.AreEqual(Visibility.Collapsed, setup.DoneStartText.Visibility);
                                Assert.AreEqual(Visibility.Visible, setup.DoneIndexText.Visibility);
                                Assert.AreEqual(setup.ReaderText.Text, setup.DoneIndexText.Text);
                            }
                            w.SetEngineStatus(SettingsWindow.EngineStatus.Ready);
                            Assert.AreEqual(Visibility.Visible, setup.DoneStartText.Visibility);
                            Assert.AreEqual(Visibility.Collapsed, setup.DoneIndexText.Visibility);

                            // The old matcher can still be in memory after the player switches away.
                            LocalSubtitlePair.Disable("Genshin", "EN");
                            w.UpdateDashboardStatus();
                            Assert.AreEqual(Visibility.Collapsed, setup.DoneStartText.Visibility);
                            Assert.AreNotEqual(ready, w.DashDictStatus.Text);
                        }
                        finally
                        {
                            setup.Close();
                            if (savedAuto == null) AppConfig.Remove(autoKey);
                            else AppConfig.Set(autoKey, savedAuto);
                            w.ActiveLocalPair.Select("EN");
                            w.IsEngineReady = null;
                            w.SetEngineStatus(readerState);
                            Install("nowy");
                        }
                        File.WriteAllText(spanishFile, """{"2":"Otro juego"}""");
                        Pump(w.ChangeLocalSubtitlesAsync(local));
                        Assert.AreEqual("Los barcos salen pronto.", w.contentDict[Line]);
                        Pump(w.ChangeLocalSubtitlesAsync(disable: true));
                        Assert.IsNull(w.ActiveLocalPair);
                        Assert.AreEqual("nowy", w.contentDict[Line]);
                        Pump(w.ChangeLocalSubtitlesAsync());
                        Assert.AreEqual("Los barcos salen pronto.", w.contentDict[Line]);
                        var backOnPack = new TaskCompletionSource();
                        w.OnStackApplied = (_, _, _) => backOnPack.TrySetResult();
                        Pump(w.SelectPackAsync(new TranslationPackInfo { Game = "Genshin", Language = "PL",
                            LocalPath = GameDataPaths.TextMapJson("Genshin", "PL") },
                            _ => throw new InvalidOperationException("The selected pack is installed.")));
                        Pump(backOnPack.Task);
                        w.OnStackApplied = null;
                        Assert.IsNull(w.ActiveLocalPair);
                        Assert.AreEqual("nowy", w.contentDict[Line]);

                        // A selected exact pair is not active yet. A name edit behind the
                        // first request capture must queue the replacement before that swap.
                        File.WriteAllText(spanishFile, """{"1":"¿Cuándo salen los barcos, {NICKNAME}?"}""");
                        AppConfig.Set("PlayerName", "Mira");
                        LocalSubtitlePair.Import("Genshin", "ES", "EN", local).Select("EN");
                        Task opening = w.ReloadTranslationAsync(TranslationReloadScope.Pack, "first exact source");
                        var edit = w.Dispatcher.InvokeAsync(() =>
                        {
                            Assert.IsNull(w.ActiveLocalPair);
                            w.PlayerNameTextBox.Text = "Rina";
                            return w.ApplyPlayerNameAsync();
                        });
                        Pump(Task.WhenAll(opening, edit.Task.Unwrap()));
                        Assert.AreEqual("ES", w.ActiveLocalPair?.Source);
                        Assert.AreEqual(Line, w.Matcher.FindClosestMatch("¿Cuándo salen los barcos, Rina?", out _));
                        Assert.IsTrue(string.IsNullOrEmpty(w.Matcher.FindClosestMatch("¿Cuándo salen los barcos, Mira?", out _)));

                        // The imported source has its own setting and cannot consume the English graph.
                        File.WriteAllText(spanishFile, """{"1":"Los barcos salen pronto."}""");
                        w.LocalSource.SelectedValue = "ES";
                        w.LocalTarget.SelectedValue = "EN";
                        Pump(w.ChangeLocalSubtitlesAsync(local));
                        Assert.AreEqual("ES", w.ActiveLocalPair?.Source);
                        Assert.IsNull(w.ContextEngine);
                        Assert.AreEqual("EN", AppConfig.Get("Input", ""));
                        Assert.AreEqual("PL", AppConfig.Get("Output", ""));
                        Assert.AreEqual(Line, new SubtitleResolver().Resolve("Los barcos salen pronto.", "", w.ContextEngine, w.Matcher, w.contentDict).Content);
                        Assert.IsTrue(string.IsNullOrEmpty(w.Matcher.FindClosestMatch("Los barcos no salen pronto.", out _)));

                        // An index containing only a name template cannot be applied without a name.
                        // Both switch paths must leave the working matcher and saved revision intact.
                        AppConfig.Set("PlayerName", "");
                        File.WriteAllText(Path.Combine(local, "TextMapFR.json"), """{"1":"Voici les bateaux."}""");
                        var earlier = LocalSubtitlePair.Import("Genshin", "FR", "EN", local);
                        earlier.Select("EN");
                        w.ActiveLocalPair.Select("EN");
                        File.WriteAllText(Path.Combine(local, "TextMapFR.json"), """{"1":"Comment vas-tu, {NICKNAME} ?"}""");
                        w.LocalSource.SelectedValue = "FR";
                        w.LocalTarget.SelectedValue = "EN";
                        var working = w.Matcher;
                        foreach (bool deferred in new[] { false, true })
                        {
                            // A quit at the restart decision must not persist the invalid selection.
                            bool exposed = false;
                            w.GameSwitchAwaitsRestart = () =>
                            {
                                exposed |= w.ActiveLocalPair != LocalSubtitlePair.Selected("Genshin", "EN");
                                return deferred;
                            };
                            try { Pump(w.ChangeLocalSubtitlesAsync(local)); }
                            finally { w.GameSwitchAwaitsRestart = null; }
                            Assert.IsFalse(exposed);
                            Assert.AreSame(working, w.Matcher);
                            Assert.AreEqual("ES", w.ActiveLocalPair?.Source);
                            Assert.AreEqual(w.ActiveLocalPair, LocalSubtitlePair.Selected("Genshin", "EN"));
                            Assert.IsTrue(w.IsMatcherReady);
                            Assert.AreEqual(earlier, LocalSubtitlePair.Registered("Genshin", "FR", "EN"));
                            earlier.Verify();
                        }
                        // With a saved template the first await is verification. Gate its
                        // worker at context entry so the empty name has been captured but
                        // NoMatches cannot return before the edit. No delay or app hook.
                        LocalSubtitlePair.Import("Genshin", "FR", "EN", local).Select("EN", retainPrevious: true);
                        w.ActiveLocalPair.Select("EN");
                        var edited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var pause = new AsyncLocal<bool>(change =>
                        {
                            if (change.ThreadContextChanged && change.CurrentValue && !w.Dispatcher.CheckAccess())
                                edited.Task.Wait(TimeSpan.FromSeconds(10));
                        });
                        Task checking;
                        pause.Value = true;
                        try
                        {
                            checking = w.ChangeLocalSubtitlesAsync();
                            AppConfig.Set("PlayerName", "Mira");
                        }
                        finally { pause.Value = false; edited.SetResult(); }
                        Pump(checking);
                        Assert.AreEqual(Line, w.Matcher.FindClosestMatch("Comment vas-tu, Mira ?", out _));
                        Assert.AreEqual("FR", w.ActiveLocalPair?.Source);
                        Assert.IsFalse(File.Exists(earlier.FilePath()));
                        // Queue the second change behind request capture but ahead of the first swap.
                        w.PlayerNameTextBox.Text = "Rina";
                        var rename = w.ApplyPlayerNameAsync();
                        var clear = w.Dispatcher.InvokeAsync(() =>
                        {
                            w.PlayerNameTextBox.Text = "";
                            return w.ApplyPlayerNameAsync();
                        });
                        Pump(Task.WhenAll(rename, clear.Task.Unwrap()));
                        Assert.AreEqual("Mira", AppConfig.Get("PlayerName", ""));
                        Assert.AreEqual("Mira", w.PlayerNameTextBox.Text);
                        Assert.AreEqual(Line, w.Matcher.FindClosestMatch("Comment vas-tu, Mira ?", out _));

                        // A CPU recovery can replace the reader after subtitles have already started.
                        File.WriteAllText(Path.Combine(local, "TextMapFR.json"), """{"1":"Les bateaux partent bientôt."}""");
                        w.LocalSource.SelectedValue = "FR";
                        w.LocalTarget.SelectedValue = "EN";
                        Pump(w.ChangeLocalSubtitlesAsync(local));
                        Assert.AreEqual("FR", w.ActiveLocalPair?.Source);
                        Assert.IsTrue(w.IsMatcherReady);
                        var fallback = OcrModelProfiles.Resolve(OcrModelProfiles.CompatibilityId, "FR");
                        using (var reader = new PaddleOCRSharp.PaddleOCREngine(
                            fallback.CreateModelConfig(Path.Combine(AppContext.BaseDirectory, "inference")),
                            new PaddleOCRSharp.OCRParameter { use_gpu = false, cpu_math_library_num_threads = 2 }))
                        {
                            bool runningOcr = true;
                            w.IsOcrRunning = () => runningOcr;
                            w.OnToggleOCR = () => runningOcr = false;
                            w.SetEngineStatus(SettingsWindow.EngineStatus.Loading);
                            w.engine = reader;
                            w.SetEngineStatus(SettingsWindow.EngineStatus.Ready);
                            Assert.IsFalse(runningOcr);
                            Assert.IsFalse(w.IsMatcherReady);

                            // Supersede the incompatible request between dispatcher capture
                            // and its restart decision. The old request must not prompt.
                            Task obsolete = w.ReloadTranslationAsync(TranslationReloadScope.Pack, "reader fallback");
                            var newer = w.Dispatcher.InvokeAsync(() => AppConfig.Set("PlayerName", "Rina"));
                            Pump(Task.WhenAll(obsolete, newer.Task));
                            Assert.IsNull(AppRestartPrompt.Router.Pending);
                            AppConfig.Set("PlayerName", "Mira");

                            // A valid but incompatible reader asks for a restart while the game
                            // is in front. Losing the file must retire just that queued reason.
                            var other = new GI_Subtitles.Views.Shell.RestartRequest { Title = "Other", Body = "Other", Tag = "other" };
                            AppRestartPrompt.Router.Request(other);
                            Pump(w.ReloadTranslationAsync(TranslationReloadScope.Pack, "reader needs restart"));
                            Assert.AreEqual(SettingsWindow.TranslationRestartTag, AppRestartPrompt.Router.Pending?.Tag);
                            Assert.IsTrue(AppRestartPrompt.Router.DialogOwed);
                            using (File.Open(w.ActiveLocalPair.FilePath(), FileMode.Open, FileAccess.Read, FileShare.None))
                                Pump(w.ReloadTranslationAsync(TranslationReloadScope.Pack, "index no longer readable"));
                            Assert.IsTrue(w.LocalIndexUnavailable);
                            Assert.AreSame(other, AppRestartPrompt.Router.Pending);
                            Assert.IsTrue(AppRestartPrompt.Router.DialogOwed);
                            AppRestartPrompt.Router.Settle(other.Tag);
                            Assert.IsNull(AppRestartPrompt.Router.Pending);
                            Assert.IsFalse(AppRestartPrompt.Router.DialogOwed);
                            w.engine = null;
                            w.UpdateDashboardStatus();
                            Assert.AreNotEqual(ready, w.DashDictStatus.Text, "a failed local index must not look ready");
                        }
                        w.ContextEngine = new NormalizedDialogueContext();
                        Pump(w.ChangeLocalSubtitlesAsync(disable: true));
                        Assert.IsNull(w.ActiveLocalPair);
                        Assert.AreEqual("nowy", w.contentDict[Line]);

                        // Two choices for one game. Only the newest successful download may activate a pack.
                        var first = new TaskCompletionSource<bool>();
                        var latest = new TaskCompletionSource<bool>();
                        Task spanish = SelectRemote("ES", first);
                        Task german = SelectRemote("DE", latest);
                        first.SetResult(true);
                        Pump(spanish);
                        Assert.AreEqual("Genshin", AppConfig.Get("Game", ""));
                        Assert.AreEqual("PL", AppConfig.Get("Output", ""));
                        latest.SetResult(true);
                        Pump(german);
                        Assert.AreEqual("StarRail", AppConfig.Get("Game", ""));
                        Assert.AreEqual("DE", AppConfig.Get("Output", ""));
                    }
                    finally
                    {
                        // Really closed: Close() only hides it, and its startup-status subscription would outlive the test.
                        w.RealClose();
                    }
                }
                finally
                {
                    AppRestartPrompt.Router = realRouter;
                    LocalSubtitlePair.Disable("Genshin", "EN");
                    var saved = LocalSubtitlePair.Registered("Genshin", "EN", "ES");
                    AppConfig.Remove("LocalSubtitles.Genshin.EN.ES");
                    saved?.DiscardIfUnused();
                    var reverse = LocalSubtitlePair.Registered("Genshin", "ES", "EN");
                    AppConfig.Remove("LocalSubtitles.Genshin.ES.EN");
                    reverse?.DiscardIfUnused();
                    var french = LocalSubtitlePair.Registered("Genshin", "FR", "EN");
                    AppConfig.Remove("LocalSubtitles.Genshin.FR.EN");
                    french?.DiscardIfUnused();
                    File.Delete(Path.Combine(local, "TextMapFR.json"));
                    File.Delete(Path.Combine(local, "TextMapES.json"));
                    foreach (string f in Directory.GetFiles(dir, "TextMap*")) { try { File.Delete(f); } catch { /* best-effort */ } }
                }
            });
        }
    }
}
