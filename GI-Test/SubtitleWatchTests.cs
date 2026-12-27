using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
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
    /// <summary>Kaption left open gets the subtitles published meanwhile, and never at a moment the player would notice.</summary>
    [TestClass]
    [DoNotParallelize]
    public class SubtitleWatchTests
    {
        public TestContext TestContext { get; set; }

        /// <summary>A start that got no answer heals within minutes, not at the next look hours later, but not while the player reads.</summary>
        [TestMethod]
        [Timeout(30_000, CooperativeCancellation = true)]
        public async Task AFailedStart_IsTriedAgainSoon_AndNeverWhileReading()
        {
            bool reading = true;
            var passes = new List<bool>();
            var healed = new TaskCompletionSource();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
            var watch = new SubtitleWatch(() => reading, (retry, _) =>
            {
                Assert.IsFalse(reading);
                passes.Add(retry);
                if (passes.Count == 2) healed.SetResult();
                return Task.FromResult(passes.Count == 2);
            }) { Interval = TimeSpan.FromHours(3), Retry = [TimeSpan.FromMilliseconds(20)], ReadingPoll = TimeSpan.FromMilliseconds(10), Settle = TimeSpan.Zero };

            Task run = watch.RunAsync(startComplete: false, stop.Token);
            await Task.Delay(200);
            Assert.AreEqual(0, passes.Count, "the player reads");
            reading = false;
            // A look that failed its own check ends the run, and the assertion below shows why.
            while (!healed.Task.IsCompleted && !run.IsCompleted)
            {
                await Task.Delay(5, TestContext.CancellationToken);
                watch.BackOnline();   // past the quick tries it would wait three hours
            }
            await Task.Delay(100);
            if (run.IsCompleted) await run;
            Assert.AreEqual(2, passes.Count, "healed: the next look is hours away");
            stop.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => run);
        }

        /// <summary>A pack that came while its bundle did not is used once the bundle answers, not after the next restart.</summary>
        [TestMethod]
        public async Task APackWhoseBundleFailed_IsReportedByTheNextLook()
        {
            using var fake = TestProtection.UseFakeLicense();
            var license = GI_Subtitles.App.LicenseService;
            license.CurrentActivation.DeviceSessionJwt = "fake-jwt-for-tests";
            license.CurrentActivation.DistributionKey = new byte[32];
            byte[] pack = null;
            string version = null;
            bool bundleAnswers = true;
            using var server = new StubApi(path =>
            {
                if (path.Contains("/files?"))
                    return (200, Encoding.UTF8.GetBytes($$"""{"items":[{"id":"{{version}}","game":"wuwa","language":"pl","version":"{{version}}","file_size":{{pack.Length}},"file_sha256":"{{Convert.ToHexString(SHA256.HashData(pack))}}"}]}"""));
                if (path.Contains("/gamedata")) return bundleAnswers ? (200, """{"items":[]}"""u8.ToArray()) : (503, "{}"u8.ToArray());
                return path.Contains("/download/") ? (200, pack) : (404, "{}"u8.ToArray());
            });
            void Publish(string v) => (version, pack) = (v, Encoding.UTF8.GetBytes($$"""{"The tide is coming in":"{{v}}"}"""));
            Task<SubtitleRefreshResult> Look() => SubtitleRefresh.RunAsync(license, "WuWa", "EN", "PL", force: false, TestContext.CancellationToken);

            AppConfig.Set("ApiUrl", server.BaseUrl);
            string dir = Directory.CreateDirectory(GameDataPaths.GameDir("WuWa")).FullName;
            void Clear()
            {
                foreach (string f in Directory.GetFiles(dir, "TextMap*")) File.Delete(f);
                File.Delete(GameDataPaths.ManifestFile);
            }
            try
            {
                Clear();
                File.WriteAllText(GameDataPaths.TextMapJson("WuWa", "EN"), """{"1":"The tide is coming in"}""");
                Publish("3.0.0-r1");
                Assert.AreEqual(0, (await Look()).Updated.Count, "a first install is loaded, not swapped in");

                Publish("4.0.0-r1");
                bundleAnswers = false;
                var failed = await Look();
                Assert.AreEqual(0, failed.Updated.Count, "the pack's ids belong to a bundle that is not here yet");
                Assert.IsFalse(failed.Complete);

                bundleAnswers = true;
                var healed = await Look();
                CollectionAssert.AreEqual(new[] { ("WuWa", "PL") }, healed.Updated.ToArray());
                Assert.IsTrue(healed.Complete && healed.NewGameVersion);
                Assert.AreEqual(0, (await Look()).Updated.Count, "told once");
            }
            finally
            {
                AppConfig.Remove("ApiUrl");
                try { Clear(); } catch { /* best-effort */ }
            }
        }

        /// <summary>The real window, sync and swap against a loopback server.</summary>
        [TestMethod]
        public void APackPublishedWhileKaptionRuns_IsUsedWithoutARestart_OnceReadingStops()
        {
            const string line = "The wind is picking up and the ships are leaving early";
            RunSta(() =>
            {
                using var license = TestProtection.UseFakeLicense();
                var activation = GI_Subtitles.App.LicenseService.CurrentActivation;
                activation.DeviceSessionJwt = "fake-jwt-for-tests";
                activation.DistributionKey = new byte[32];

                byte[] published = null;
                string version = null;
                Action onDownload = null;
                using var server = new StubApi(path =>
                {
                    if (path.Contains("/files?"))
                        return (200, Encoding.UTF8.GetBytes($$"""{"items":[{"id":"{{version}}","game":"starrail","language":"pl","version":"{{version}}","file_size":{{published.Length}},"file_sha256":"{{Convert.ToHexString(SHA256.HashData(published))}}"}]}"""));
                    if (!path.Contains("/download/") || path.Contains("gamedata")) return (404, "{}"u8.ToArray());
                    onDownload?.Invoke();
                    return (200, published);
                });
                void Publish(string v, string polish) => (version, published) = (v, Encoding.UTF8.GetBytes($$"""{"{{line}}":"{{polish}}"}"""));

                AppConfig.Set("ApiUrl", server.BaseUrl);
                AppConfig.Set("Game", "StarRail");
                AppConfig.Set("Input", "EN");
                AppConfig.Set("Output", "PL");
                AppConfig.Remove("Output2");
                string dir = Directory.CreateDirectory(GameDataPaths.GameDir("StarRail")).FullName;
                void Clear()
                {
                    foreach (string f in Directory.GetFiles(dir, "TextMap*")) File.Delete(f);
                    File.Delete(GameDataPaths.ManifestFile);
                }
                try
                {
                    Clear();
                    File.WriteAllText(GameDataPaths.TextMapJson("StarRail", "EN"), $$"""{"1":"{{line}}"}""");
                    // Asked a moment ago, so the public mirror is left alone.
                    File.WriteAllText(Path.Combine(dir, "TextMapEN.meta.json"), $$"""{"checked_at_unix":{{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}}}""");
                    Publish("4.0.0-r1", "stary");
                    var install = new DictionarySyncService(new GI_Subtitles.Services.Network.KaptionApiClient(), GI_Subtitles.App.LicenseService, FileProtectionFactory.Create());
                    Pump(Task.Run(() => install.SyncAsync("StarRail", "PL", CancellationToken.None)));

                    long memory = 32L << 30;
                    bool reading = false;
                    var w = new SettingsWindow("2.5.0", null, 1.0) { AvailableMemory = () => memory, IsOcrRunning = () => reading };
                    try
                    {
                        Pump(w.CheckDataAsync());
                        Assert.AreEqual("stary", w.contentDict[line]);

                        Publish("4.0.0-r2", "nowy");
                        onDownload = () => reading = true;   // the player starts while it downloads
                        var check = w.CheckForNewSubtitlesAsync(false, CancellationToken.None);
                        var until = DateTime.UtcNow.AddSeconds(3);
                        while (DateTime.UtcNow < until) { DoEvents(); Thread.Sleep(5); }
                        Assert.IsTrue(reading && !check.IsCompleted, "the swap waits for the player");
                        Assert.AreEqual("stary", w.contentDict[line]);
                        onDownload = null;
                        reading = false;
                        Pump(check);
                        Assert.IsTrue(check.Result);
                        Assert.AreEqual("nowy", w.contentDict[line]);

                        // A small PC: no second index beside the running one, and no question about a restart for a fix.
                        memory = 0;
                        Publish("4.0.0-r3", "najnowszy");
                        Pump(w.CheckForNewSubtitlesAsync(false, CancellationToken.None));
                        Assert.AreEqual("nowy", w.contentDict[line]);
                        Assert.IsNull(AppRestartPrompt.Router.Pending);
                    }
                    finally { w.RealClose(); }

                    var next = new SettingsWindow("2.5.0", null, 1.0) { AvailableMemory = () => 32L << 30 };
                    try { Pump(next.CheckDataAsync()); Assert.AreEqual("najnowszy", next.contentDict[line]); }
                    finally { next.RealClose(); }
                }
                finally
                {
                    AppConfig.Remove("ApiUrl");
                    AppConfig.Set("Game", "Genshin");
                    try { Clear(); } catch { /* best-effort */ }
                }
            });
        }

        private static void Pump(Task task)
        {
            var until = DateTime.UtcNow.AddSeconds(60);
            while (!task.IsCompleted)
            {
                Assert.IsTrue(DateTime.UtcNow < until, "it did not finish");
                DoEvents();
                Thread.Sleep(5);
            }
            task.GetAwaiter().GetResult();
        }
    }
}
