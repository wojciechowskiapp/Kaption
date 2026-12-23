using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Models;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.OCR;
using GI_Subtitles.Services.Security;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Views;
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

        [TestMethod]
        public void APackUpdate_IsLoadedByTheWindowWhileItKeepsTheOldOne_AndTheRestartCardGoes()
        {
            RunSta(() =>
            {
                using var license = TestProtection.UseFakeLicense();
                AppConfig.Set("Game", "Genshin");
                AppConfig.Set("Input", "EN");
                AppConfig.Set("Output", "PL");
                AppConfig.Remove("Output2");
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
                        string spanishFile = Path.Combine(local, "TextMapES.json");
                        File.WriteAllText(spanishFile, """{"1":"Los barcos salen pronto."}""");
                        w.LocalTarget.SelectedValue = "ES";
                        Pump(w.ChangeLocalSubtitlesAsync(local));
                        Assert.AreEqual("ES", w.ActiveLocalPair?.Target);
                        Assert.AreEqual("PL", AppConfig.Get("Output", ""));
                        Assert.AreEqual("Los barcos salen pronto.", new SubtitleResolver().Resolve(Line, "", w.ContextEngine, w.Matcher, w.contentDict).Content);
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
                    AppConfig.Set("Game", "Genshin");
                    AppConfig.Set("Output", "PL");
                    foreach (string f in Directory.GetFiles(dir, "TextMap*")) { try { File.Delete(f); } catch { /* best-effort */ } }
                }
            });
        }
    }
}
