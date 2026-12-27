// ─────────────────────────────────────────────────────────────────────────────
//  GamedataRecoveryTests.cs
//  ---------------------------------------------------------------------------
//  The pieces SettingsWindow combines to recover a gamedata bundle that fails
//  HMAC on this device (GlitchTip 7884595): the once-per-game gate, and marking
//  the manifest row so the next sync downloads the bundle even though its
//  published sha has not changed. The manifest is a temporary file.
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Security;
using GI_Subtitles.Services.Translation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ManifestEntry = GI_Subtitles.Services.Translation.GamedataSyncService.GamedataManifestEntry;

namespace GI_Test
{
    [TestClass]
    public class GamedataRecoveryTests
    {
        private string _scratch;
        private string _manifestPath;

        [TestInitialize]
        public void Setup()
        {
            _scratch = Path.Combine(Path.GetTempPath(), "GamedataRecoveryTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_scratch);
            _manifestPath = Path.Combine(_scratch, "gamedata-manifest.json");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { if (Directory.Exists(_scratch)) Directory.Delete(_scratch, true); } catch { /* best-effort */ }
        }

        // ── once-per-game gate ───────────────────────────────────────────

        [TestMethod]
        public void Gate_StaleBundle_AllowsOneAttemptPerGame()
        {
            var gate = new GamedataRecoveryGate();

            Assert.IsTrue(gate.TryBegin("ZZZ", DialoguePrepareFailure.StaleMachineBoundFile));
            Assert.IsFalse(gate.TryBegin("ZZZ", DialoguePrepareFailure.StaleMachineBoundFile),
                "A second HMAC failure after re-downloading must surface, not loop.");
            Assert.IsTrue(gate.TryBegin("Genshin", DialoguePrepareFailure.StaleMachineBoundFile),
                "Each game heals independently.");
            Assert.IsTrue(gate.TryBegin("StarRail", DialoguePrepareFailure.DamagedFile), "A broken bundle heals like a foreign one.");
            Assert.IsFalse(gate.TryBegin("StarRail", DialoguePrepareFailure.DamagedFile));
        }

        [TestMethod]
        public void Gate_GameIdSpelling_DoesNotGrantASecondAttempt()
        {
            var gate = new GamedataRecoveryGate();

            Assert.IsTrue(gate.TryBegin("ZZZ", DialoguePrepareFailure.StaleMachineBoundFile));
            Assert.IsFalse(gate.TryBegin("zzz", DialoguePrepareFailure.StaleMachineBoundFile));
            Assert.IsFalse(gate.TryBegin(" Zzz ", DialoguePrepareFailure.StaleMachineBoundFile));
        }

        [TestMethod]
        public void Gate_OtherOutcomes_NeverHealAndKeepTheAttempt()
        {
            var gate = new GamedataRecoveryGate();

            Assert.IsFalse(gate.TryBegin("Genshin", DialoguePrepareFailure.None));
            Assert.IsFalse(gate.TryBegin("Genshin", DialoguePrepareFailure.Other),
                "A game mismatch or corrupt sidecar re-downloads to the same result.");
            Assert.IsTrue(gate.TryBegin("Genshin", DialoguePrepareFailure.StaleMachineBoundFile),
                "Outcomes that did not heal must not use up the one attempt.");
        }

        [TestMethod]
        public void Gate_BlankGame_NeverHeals()
        {
            var gate = new GamedataRecoveryGate();

            Assert.IsFalse(gate.TryBegin(null, DialoguePrepareFailure.StaleMachineBoundFile));
            Assert.IsFalse(gate.TryBegin("  ", DialoguePrepareFailure.StaleMachineBoundFile));
        }

        // ── asking for the installed bundle again ────────────────────────

        [TestMethod]
        public void MarkForRepair_AsksForThatGamesBundleAgain_AndKeepsItsRow()
        {
            WriteManifest(("gamedata/genshin", "7.1"), ("gamedata/zzz", "3.3"));

            Assert.IsTrue(GamedataSyncService.MarkForRepair("Genshin", FileRepair.Damaged, _manifestPath));
            Assert.IsFalse(GamedataSyncService.MarkForRepair("StarRail", FileRepair.Damaged, _manifestPath));

            var rows = ReadManifest();
            Assert.AreEqual((true, "7.1"), (rows["gamedata/genshin"].Refetch, rows["gamedata/genshin"].Version));
            Assert.IsFalse(rows["gamedata/zzz"].Refetch);
        }

        // ── two callers at a start ───────────────────────────────────────

        /// <summary>
        /// The start's subtitle check and the load ask for the same bundle at once. It is fetched one time and both can
        /// go on, also when the first caller runs out of its own time.
        /// </summary>
        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        [DoNotParallelize] // one activation.dat per test process
        public async Task TwoCallersAtOnce_FetchTheBundleOnce(bool firstGivesUp)
        {
            string game = "BundleOnce_" + Guid.NewGuid().ToString("N")[..8];
            byte[] bundle = """{"bundle_version":2,"dialog_graph":{},"hash_to_dialogs":{},"npc_names":{},"talk_index":{},"quest_info":{}}"""u8.ToArray();
            string list = $$"""{"items":[{"id":"gd_1","game":"{{game}}","version":"1.0","file_size":{{bundle.Length}},"file_sha256":"{{Convert.ToHexString(SHA256.HashData(bundle))}}","released_at":1}]}""";
            using var bothAsked = new ManualResetEventSlim();
            using var server = new StubApi(path =>
            {
                bothAsked.Wait(TimeSpan.FromSeconds(20));
                return (200, path.Contains("/download/") ? bundle : Encoding.UTF8.GetBytes(list));
            });
            var activation = TestProtection.FakeActivation();
            activation.DistributionKey = new byte[32];
            ActivationStore.Save(activation);
            var shown = new List<DictionarySyncService.DownloadProgressInfo>();
            void Show(DictionarySyncService.DownloadProgressInfo progress) { lock (shown) shown.Add(progress); }
            DictionarySyncService.DownloadProgress += Show;
            try
            {
                var api = new KaptionApiClient(server.BaseUrl);
                using var license = new LicenseService(api);
                using var firstsTime = new CancellationTokenSource();
                var first = new GamedataSyncService(api, license, TestProtection.Create()).SyncAsync(game, firstsTime.Token, "fv_1");
                var second = new GamedataSyncService(api, license, TestProtection.Create()).SyncAsync(game, CancellationToken.None, "fv_1", showProgress: true);
                for (int i = 0; server.Paths.Count == 0 && i < 1_000; i++) await Task.Delay(10);
                Assert.AreNotEqual(0, server.Paths.Count, "no request left the first caller");
                if (firstGivesUp) firstsTime.Cancel();
                bothAsked.Set();

                var (one, two) = (await first, await second);
                Assert.AreEqual(!firstGivesUp, one.Downloaded || one.UpToDate, one.Message);
                Assert.IsTrue(two.Downloaded || two.UpToDate, two.Message);
                Assert.AreEqual(1, server.Paths.Count(p => p.Contains("/download/")));
                Assert.AreEqual(firstGivesUp, two.Downloaded, "only the one that fetched it reports new files: at a start they ask for a restart");
                lock (shown) Assert.IsTrue(shown.Any(p => p?.Game == game) && shown[^1] == null, "the caller whose player waits sees the download, also one it only joined");
            }
            finally
            {
                DictionarySyncService.DownloadProgress -= Show;
                bothAsked.Set();
                ActivationStore.Clear();
                if (Directory.Exists(GameDataPaths.GameDir(game))) Directory.Delete(GameDataPaths.GameDir(game), true);
            }
        }

        // ── fixtures ─────────────────────────────────────────────────────

        private void WriteManifest(params (string key, string version)[] rows)
        {
            var manifest = new Dictionary<string, ManifestEntry>();
            foreach (var (key, version) in rows)
            {
                manifest[key] = new ManifestEntry
                {
                    Game = key.Substring("gamedata/".Length),
                    Version = version,
                    FileSha256 = "ab12cd34",
                    DownloadedAtUnix = 1_700_000_000,
                };
            }
            File.WriteAllText(_manifestPath, JsonSerializer.Serialize(manifest, JsonDefaults.Indented));
        }

        private Dictionary<string, ManifestEntry> ReadManifest() =>
            JsonSerializer.Deserialize<Dictionary<string, ManifestEntry>>(
                File.ReadAllText(_manifestPath), JsonDefaults.Options);
    }
}
