using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Data;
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
                File.WriteAllText(en, "{\"1\":\"x\"}");
                // Whatever is in front of the test run must not get a dialog: a router that always finds the game in front.
                var realRouter = AppRestartPrompt.Router;
                AppRestartPrompt.Router = new GI_Subtitles.Views.Shell.RestartRouter(() => false, _ => false, () => { });
                try
                {
                    Install("stary");
                    var w = new SettingsWindow("2.5.0", null, 1.0);
                    try
                    {
                        // A context that is already there keeps the reload to the pack (no graph to fetch in a test).
                        w.ContextEngine = new NormalizedDialogueContext();

                        Pump(w.ReloadTranslationAsync(TranslationReloadScope.Pack, "first load"));
                        var running = w.Matcher;
                        var runningDictionary = w.contentDict;
                        Assert.AreEqual("stary", new SubtitleResolver().Resolve(Line, "", w.ContextEngine, running, runningDictionary).Content);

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
                    foreach (string f in Directory.GetFiles(dir, "TextMap*")) { try { File.Delete(f); } catch { /* best-effort */ } }
                }
            });
        }
    }
}
